using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;
using OpenCvSharp;

namespace SoulLink.CoopSeat;

internal static class Program
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    private static async Task<int> Main(string[] args)
    {
#if SOLO_MAP_REPLAY
        if (args is ["--verify-pot-teleport", var route07, var route09])
        {
            try
            {
                Cv2.SetNumThreads(2);
                await SeatTeleport.VerifySoloWaypointAsync(route07, route09);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"07 线地图回放失败 · {error.Message}");
                return 1;
            }
        }
#endif
        if (args.Length > 0 && args[0] is "--verify" or "--verify-map" or "--verify-layered-map") Cv2.SetNumThreads(2);
        if (args is ["--convert-route", var source, var destination])
            return SoulRoute.ConvertFile(source, destination);
        if (args is ["--verify-navigation"])
        {
            Cv2.SetNumThreads(2);
            SeatNavigation.Verify(null);
            return 0;
        }
        if (args is ["--verify-layered-map", var ground, var details, var underground])
            return SeatNavigation.VerifyLayeredMapFrames(ground, details, underground) ? 0 : 1;
        if (args is ["--verify-map", var seat, .. var frames] && seat is "2" or "3" or "4" && frames.Length > 0)
            return SeatNavigation.VerifyMapFrames(int.Parse(seat), frames) ? 0 : 1;
        if (args.Length is 1 or 2 && args[0] == "--verify")
        {
            // Offline only. No game lookup, launch, capture or input on this path.
            try
            {
                var test = new Job("", 2, "{}", "", "", [], "", [], null);
                var legacy = test with { Root = AppContext.BaseDirectory };
                if (!GuestDispatch.Accepts(GuestDispatch.V2, test) || GuestDispatch.Accepts(GuestDispatch.V2, legacy) ||
                    !GuestDispatch.Accepts(GuestDispatch.V1, legacy) || GuestDispatch.Accepts(GuestDispatch.V1, test))
                    throw new InvalidDataException("独立和旧版占位派单格式未正确区分。");
                await GuestScript.VerifyAsync(AppContext.BaseDirectory);
                await SoloCheck.VerifyAsync();
                SeatNavigation.Verify(args.Length == 2 ? args[1] : null);
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"离线验证失败 {error.GetType().Name} {error.StackTrace}");
                return 1;
            }
        }
        if (args is not ["--session-worker", var endpoint, var parent] ||
            !endpoint.StartsWith("SoulLinkWorker-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(endpoint.AsSpan("SoulLinkWorker-".Length), "N", out _) ||
            !uint.TryParse(parent, out uint hostPid)) return 2;
        using var lifetime = new CancellationTokenSource(TimeSpan.FromMinutes(95));
        using var pipe = new NamedPipeClientStream(".", endpoint, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        string stage = "";
        string? reason = null;
        bool diagnostics = false;
        try
        {
            await pipe.ConnectAsync(12000, lifetime.Token);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint peer) || peer != hostPid) return 3;
            using var exclusive = new Semaphore(1, 1, @"Local\SoulLink.GameAutomation.Exclusive");
            if (!exclusive.WaitOne(0))
            {
                await Wire.Write(pipe, new Signal("error", "本会话已有游戏任务"), lifetime.Token);
                return 1;
            }
            try
            {
                var job = await Wire.Read<Job>(pipe, lifetime.Token);
                diagnostics = job.Diagnostics;
                var replies = Channel.CreateBounded<Signal>(1);
                var pump = WatchAsync(pipe, replies.Writer, lifetime);
                try
                {
                    var ct = lifetime.Token;
                    async Task Meet(string key)
                    {
                        await Wire.Write(pipe, new Signal("meet", key), ct);
                        var response = await replies.Reader.ReadAsync(ct);
                        if (response != new Signal("go", key)) throw new InvalidDataException();
                    }
                    void Report(string value) => Wire.Write(pipe, new Signal("state", value), ct).GetAwaiter().GetResult();
                    void Entry(string value) => Wire.Write(pipe, new Signal("entry", value), ct).GetAwaiter().GetResult();
                    void DiagnosticStage(string value)
                    {
                        if (diagnostics) Wire.Write(pipe, new Signal(Job.DiagnosticSignal, value), ct).GetAwaiter().GetResult();
                    }
                    string Consult(GameScreen screen, Mat frame)
                    {
                        Wire.Write(pipe, new Signal("screen-advice-v1", screen.ToString()), ct).GetAwaiter().GetResult();
                        var response = replies.Reader.ReadAsync(ct).AsTask().GetAwaiter().GetResult();
                        if (response == new Signal("go", "frame") && screen == GameScreen.Unknown)
                        {
                            if (frame.Width != 1920 || frame.Height != 1080 || frame.Type() != MatType.CV_8UC3 || !frame.IsContinuous())
                                throw new InvalidDataException();
                            var data = new byte[1920 * 1080 * 3];
                            Marshal.Copy(frame.Data, data, 0, data.Length);
                            try { pipe.WriteAsync(data, ct).AsTask().GetAwaiter().GetResult(); }
                            finally { Array.Clear(data); }
                            response = replies.Reader.ReadAsync(ct).AsTask().GetAwaiter().GetResult();
                        }
                        return response is { Kind: "go", Value: "back" or "wait" or "manual" or "offline" }
                            ? response.Value : throw new InvalidDataException();
                    }
                    await RunAsync(job, Meet, Report, Entry, value => stage = value, DiagnosticStage,
                        value => reason = value, Consult, ct);
                    await Wire.Write(pipe, new Signal("done"), ct);
                }
                finally { lifetime.Cancel(); await pump; }
            }
            finally { exclusive.Release(); }
            return 0;
        }
        catch (Exception error)
        {
            // Never transmit script source, input or account data through diagnostics.
            try
            {
                using var limit = new CancellationTokenSource(1000);
                if (pipe.IsConnected)
                {
                    var diagnostic = Diagnostic(stage, error);
                    if (diagnostics)
                    {
                        string code = reason ?? DiagnosticReason(error);
                        await Wire.Write(pipe, new Signal(Job.DiagnosticSignal, "failure:" + code), limit.Token);
                    }
                    await Wire.Write(pipe, new Signal("error", diagnostic), limit.Token);
                }
            }
            catch (Exception) { /* Parent already disconnected. */ }
            return 1;
        }
    }

    private static string DiagnosticReason(Exception error) => error.GetBaseException() switch
    {
        NavigationFailure { Message: "当前原神 UID 与本轮派单账号不符" } => "game-account-mismatch",
        NavigationFailure { Message: "目标锚点显示为灰色，详情中没有传送选项，请检查是否已解锁" } => "teleport-locked",
        NavigationFailure { Message: "未识别原神队伍配置界面" } => "party-editor-missing",
        NavigationFailure { Message: "未识别原神队伍列表" } => "party-list-missing",
        NavigationFailure { Message: "管理队伍列表未翻页" } => "party-page-stuck",
        NavigationFailure { Message: "未在原神队伍列表中识别到指定队伍名" } => "party-name-missing",
        NavigationFailure { Message: "队伍列表存在同名队伍" } => "party-name-ambiguous",
        NavigationFailure { Message: "未核实选择队伍按钮" or "选中后未核实队伍名称" } => "party-selection-unverified",
        NavigationFailure { Message: "未确认指定队伍已出战" } => "party-deploy-unverified",
        NavigationFailure { Message: "未在本机队伍栏识别到指定角色" } => "party-avatar-missing",
        NavigationFailure { Message: "未确认指定角色已出战" } => "party-avatar-unverified",
        NavigationFailure failure when failure.Message.StartsWith("窗口采集失败 · ", StringComparison.Ordinal) => "capture-failed",
        NavigationFailure { Message: "传送后主界面已出现，但未能核实预期落点" } => "arrival-unverified",
        NavigationFailure { Message: "触发传送后未等到游戏主界面" } => "arrival-loading",
        NavigationFailure { Message: "落地后未等到稳定位置和可用的 T 提示" } => "transform-not-ready",
        NavigationFailure { Message: "按 T 后未到达附身起跳位置，已停止起跳" } => "transform-unconfirmed",
        NavigationFailure { Message: "已定位，无法确认小地图角色三角箭头" } => "heading-missing",
        NavigationFailure { Message: "小地图定位失败或坐标跳变" } => "position-lost",
        NavigationFailure { Message: "移动期间定位超时，已松开按键" } => "motion-stall",
        NavigationFailure { Message: "未能确认返回原神主界面" } => "world-missing",
        NavigationFailure { Message: "路线节点移动时间已用完" } => "solo-node-limit",
        NavigationFailure { Message: "起飞时连续攀墙，未能脱离障碍" } => "fly-blocked",
        NavigationFailure { Message: "未能确认大地图区域菜单或目标入口" } => "map-menu-missing",
        NavigationFailure { Message: "地图拖动未响应且未找到目标区域入口" } => "map-region-stalled",
        NavigationFailure { Message: "缺少区域入口且无法确认当前地图位置" } => "map-region-unknown",
        NavigationFailure { Message: "连续两次拖动后地图未移动" } => "pan-stalled",
        NavigationFailure { Message: "重拖时鼠标未到达指定位置" } => "pan-input",
        NavigationFailure { Message: "未找到避开图标的地图拖动位置" } => "pan-unsafe",
        NavigationFailure { Message: "权杖厅落点未稳定，已停止前进" } => "hall-landing",
        NavigationFailure { Message: "权杖厅偏离平台路线，已停止前进" } => "hall-platform",
        NavigationFailure failure when failure.Message.StartsWith("移动无进展，两次", StringComparison.Ordinal) => "solo-blocked",
        NavigationFailure failure when failure.Message.StartsWith("移动无进展", StringComparison.Ordinal) => "motion-blocked",
        NavigationFailure failure when failure.Message.StartsWith("镜头", StringComparison.Ordinal) => "camera-stall",
        NavigationFailure => "navigation",
        _ => ExecutionDiagnostics.ErrorCode(error)
    };

    internal static string Diagnostic(string stage, Exception error)
    {
        // Keep the reason even if the last progress report included drag coordinates.
        var cause = error.GetBaseException();
        var reason = cause is NavigationFailure failure ? failure.Message : cause.GetType().Name;
        while (stage.Length + reason.Length > 80 && stage.LastIndexOf(" · ", StringComparison.Ordinal) > 0)
        {
            var previous = stage[..^3].LastIndexOf(" · ", StringComparison.Ordinal);
            if (previous < 0) break;
            stage = stage[..(previous + 3)];
        }
        var result = stage + reason;
        return result[..Math.Min(80, result.Length)];
    }

    private static async Task WatchAsync(Stream pipe, ChannelWriter<Signal> writer, CancellationTokenSource stop)
    {
        try
        {
            while (true)
            {
                var signal = await Wire.Read<Signal>(pipe, stop.Token);
                if (signal.Kind != "go" || !writer.TryWrite(signal)) break;
            }
        }
        catch (Exception) { /* EOF and failed framing both revoke input. */ }
        finally { stop.Cancel(); writer.TryComplete(); }
    }

    private static bool Running(params string[] names)
    {
        using var self = Process.GetCurrentProcess();
        bool found = false;
        foreach (var name in names)
            foreach (var p in Process.GetProcessesByName(name))
                using (p) { if (p.SessionId == self.SessionId) found = true; }
        return found;
    }

    private static async Task RunAsync(Job job, Func<string, Task> meet, Action<string> report, Action<string> entry,
        Action<string> stage, Action<string> diagnostic, Action<string?> failureReason,
        Func<GameScreen, Mat, string> consult, CancellationToken ct)
    {
        if (job.IsGuestRelease)
        {
            stage("确认离开本车房主世界 · ");
            diagnostic("guest-release");
            if (!Running("YuanShen", "GenshinImpact")) return;
            if (Running("BetterGI"))
            {
                failureReason("bettergi-running");
                throw new NavigationFailure("BetterGI 仍在运行，未接管游戏");
            }
            Cv2.SetNumThreads(2);
            using var window = new GameWindow(ct);
            using var party = new PotParty(window);
            await party.LeaveAssignedHostAsync(job.Host, ct);
            return;
        }
        bool guest = job.Seat is >= 2 and <= 4;
        var root = AppContext.BaseDirectory;
        if (guest ? !GuestDispatch.Accepts(GuestDispatch.V2, job) : !PotRoutes.ValidJob(job))
            throw new InvalidDataException();
        stage("资源校验 · ");
        diagnostic("assets");
        var testGroups = !job.TestGuest ? [] : job.Routes.Select(id =>
            (Id: id, Routes: new GuestScriptAssets(root).SoloRoutes(id[0] - '0'))).ToArray();
        var paths = guest || job.TestGuest ? [] : job.Routes.Select(id => PotRoutes.Resolve(Path.Combine(root, "Assets/routes"), id)).ToArray();
        foreach (var path in paths) SeatRoute.Read(path, job.Avatar);
        if (guest) new GuestScriptAssets(root).ReadSource();
        if (job.Solo) DebugShots.CleanPreviousRuns();
        stage("请先关闭 BetterGI · ");
        diagnostic("game-check");
        if (Running("BetterGI"))
        {
            failureReason("bettergi-running");
            throw new InvalidOperationException("请先结束本会话的 BetterGI。");
        }
        stage("原神启动 · ");
        ct.ThrowIfCancellationRequested();
        bool running = Running("YuanShen", "GenshinImpact");
        bool launching = !running && !string.IsNullOrWhiteSpace(job.GamePath);
        if (!running && !launching)
        {
            stage("请先打开原神或绑定原神位置 · ");
            failureReason("game-missing");
            throw new FileNotFoundException();
        }
        if (launching)
        {
            stage("请检查绑定的原神位置 · ");
            diagnostic("game-path");
            failureReason("game-path-invalid");
            string path = GameExecutable.Validate(job.GamePath!);
            failureReason(null);
            // Guest dispatch already owns a turn in the same queue.
            if (!guest)
            {
                stage("等待本机错峰启动 · ");
                diagnostic("launch-wait");
                await meet("launch");
            }
            stage("原神启动 · ");
            diagnostic("game-launch");
            ct.ThrowIfCancellationRequested();
            if (Running("BetterGI"))
            {
                failureReason("bettergi-running");
                throw new InvalidOperationException();
            }
            if (!Running("YuanShen", "GenshinImpact"))
            {
                using var gameProcess = Process.Start(new ProcessStartInfo(GameExecutable.Validate(path))
                    { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! })
                    ?? throw new InvalidOperationException();
            }
            if (!guest) await meet("launched");
        }
        diagnostic("game-dispatched");
        if (guest && job.NotifyLaunch) report("dispatched");
        // Waiting for a launch slot or a job does not need OpenCV.
        Cv2.SetNumThreads(2);
        stage("原神前台窗口 · ");
        diagnostic("capture");
        async Task RemoteLogin(GameWindow window)
        {
            window.ReleaseAll();
            if (job.ReloginUsed)
            {
                report("ride:login-repeat");
                throw new NavigationFailure("本车再次出现异地登录，已放弃");
            }
            report("ride:login-start");
            if (!await window.TryReloginAfterRemoteLoginAsync(ct))
            {
                report(window.RepeatedLoginPrompt ? "ride:login-repeat" : "ride:login-failed");
                throw new NavigationFailure("未能安全返回原账号，已放弃");
            }
            using var verified = new PotParty(window);
            await verified.VerifyRoundAccountAsync(job.Self, ct);
            await meet("ride:recovered");
        }
        using var game = await WorldEntry.WaitAsync(launching, value =>
        {
            stage(value + " · ");
            entry(value);
        }, ct, consult, soloRecovery: job.Solo && !job.ExitOnly,
           remoteLogin: job.RideEvents ? RemoteLogin : null);
        // Only capture the verified game window after login, never the desktop or credentials.
        using var shots = job.Solo && job.SaveScreenshots ? new DebugShots() : null;
        if (shots is { Folder: { } screenshotFolder })
        {
            game.Shots = shots;
            diagnostic("shots-start-path");
            report(DebugScreenshotPath.SharedNotice + Path.GetFileName(screenshotFolder));
            var notify = diagnostic;
            diagnostic = code => { shots.Stage(code); notify(code); };
        }
        using var overlay = job.Solo && Environment.UserName.Equals("A3", StringComparison.OrdinalIgnoreCase)
            ? new GameWindow.PotOverlay(game) : null;
        using var nav = new SeatNavigation(root, game, ct) { Diagnostic = diagnostic, Shots = shots, Overlay = overlay };
        try
        {
            using var party = new PotParty(game);
            async Task PrepareAsync(string label, bool probe)
            {
                diagnostic("prepare-world");
                void Step(string message)
                {
                    stage(label + " · " + message + " · ");
                    if (!guest) report(label + " · " + message);
                }
                Step("核对当前世界");
                bool exited = await party.VerifySoloAsync(ct, Step, probe);
                ct.ThrowIfCancellationRequested();
                if (probe || exited) entry("已确认单人世界，世界权限为确认后可加入");
                if (job.ExitOnly || exited) entry(exited ? PotRoutes.Exited : PotRoutes.AlreadySolo);
            }
            void PartyProgress(string code)
            {
                diagnostic(code);
                if (ExecutionDiagnostics.Phase(code) is not { } description) return;
                stage(description + " · ");
                report(description);
            }
            async Task RestoreAtStatueAsync()
            {
                overlay?.Begin("99");
                report("99 · 前往明蕴镇神像复苏");
                diagnostic("route-99");
                await nav.RecoverAtMingyunAsync();
                game.NeedsStatue = false;
            }
            if (job.Solo && !job.ExitOnly && game.NeedsStatue)
            {
                await PrepareAsync("复苏", true);
                await RestoreAtStatueAsync();
            }
            if (job.ExitOnly)
            {
                await PrepareAsync("验证退出联机", true);
                return;
            }
            if (guest)
            {
                await PrepareAsync("小号占位", true);
                stage("团购脚本 · ");
                diagnostic("guest-script");
                using var js = new GuestScript(root, game, nav, party, ct);
                report("ready");
                await js.RunAsync(job.Settings, job.Seat, report, diagnostic, job.Watch);
                return;
            }
            nav.Avatar = job.Avatar;
            bool probe = true;
            foreach (var (id, testRoutes) in testGroups)
            {
                // Run only the reviewed route files. No JS login, co-op request, pickup, or holding loop.
                for (int i = 0; i < testRoutes.Length; i++)
                {
                    string prefix = $"{id} · 第 {i + 1}/{testRoutes.Length} 段 · ";
                    await PrepareAsync(id, probe);
                    diagnostic("guest-route-" + id);
                    probe = false;
                    nav.SoloProgress = point =>
                    {
                        stage(prefix + point + " · ");
                        report(prefix + point);
                    };
                    nav.MoreSoloRoutes = i + 1 < testRoutes.Length || id != testGroups[^1].Id;
                    await nav.RunAsync(testRoutes[i].Path);
                }
                stage(id + " 占位终点核对 · ");
                var end = testRoutes[^1];
                var (x, y) = await nav.PositionAsync();
                if (!double.IsFinite(x) || !double.IsFinite(y) || double.Hypot(x - end.X, y - end.Y) > 25)
                    throw new InvalidOperationException();
                diagnostic("guest-route-end-" + id);
                report($"{id} · 已确认占位终点");
            }
            if (job.TestGuest) return;
            nav.IsPotRoute = true;
            nav.InspectBundledPots = job.Solo;
            if (!job.Solo)
            {
                await PrepareAsync("联机盗罐", true);
                if (job.Rotation)
                {
                    stage("核对盗罐账号 · ");
                    diagnostic("pots-account");
                    await party.VerifyRoundAccountAsync(job.Self, ct);
                    await party.PreparePartyAsync(job.TeamName, job.Avatar, PartyProgress, ct);
                }
                stage("单人世界前往 99 · ");
                report("99 · 单人世界前往明蕴镇神像");
                diagnostic("route-99");
                await nav.RecoverAtMingyunAsync();
                game.NeedsStatue = false;
                stage("等待队员 · ");
                diagnostic("pots-wait");
                game.SuspendCapture();
                await meet("ready");
                stage("核对目标房主与队伍 · ");
                diagnostic("pots-party");
                await party.AssembleAsync(job.Self, job.Host, job.Members, ct);
                if (job.Rotation) await party.SelectActiveAvatarAsync(job.Avatar, PartyProgress, ct);
                game.SuspendCapture();
                await meet("party");
                diagnostic("pots-party-ready");
            }
            string? inspectionAvatar = null;
            for (int i = 0; i < paths.Length; ++i)
            {
                string route = job.Routes[i];
                stage(route + " 线传送 · ");
                if (job.Solo)
                {
                    overlay?.Begin(route);
                    await PrepareAsync(route, i == 0);
                    // Solo route debugging uses the deployed character. Keep matched party checks independent.
                    if (game.NeedsStatue) await RestoreAtStatueAsync();
                    nav.Avatar = await party.DeployedAvatarAsync(ct);
                    if (inspectionAvatar != null && inspectionAvatar != nav.Avatar)
                    {
                        await RestoreAtStatueAsync();
                        throw new NavigationFailure("出战角色已变化，已前往 99 明蕴镇神像，本轮未完成");
                    }
                    if (SeatNavigation.PreservesPotsFor(nav.Avatar)) inspectionAvatar = nav.Avatar;
                    bool preserving = nav.GuardedSolo;
                    nav.GuardedSolo |= SeatNavigation.PreservesPotsFor(nav.Avatar);
                    // This DEV trial is confined to the A3 solo runner. Never change
                    // the host, matched sessions, team preset or account binding.
                    if (nav.Avatar == "尼可" && Environment.UserName.Equals("A3", StringComparison.OrdinalIgnoreCase))
                    {
                        nav.ChangeSoloAvatar = async (target, token) =>
                        {
                            await party.SelectActiveAvatarAsync(target, step =>
                            {
                                if (step != "pots-avatar-retry") return;
                                overlay?.Log("动作中，重试切换" + target);
                                shots?.Stage("swap-retry");
                                report($"{route} · 动作中切换未生效，已复核后重试 {target}");
                            }, token, retryBlocked: true);
                            if (PotRoutes.AvatarKey(await party.DeployedAvatarAsync(token)) != PotRoutes.AvatarKey(target))
                                throw new NavigationFailure("未确认策略角色，停止操作");
                        };
                        report("单人实跑 · 尼可跑图补盾，万叶聚怪，拾取圣遗物");
                    }
                    else if (nav.GuardedSolo && !preserving)
                    {
                        diagnostic("pots-preserved");
                        report(Environment.UserName.Equals("A3", StringComparison.OrdinalIgnoreCase)
                            ? "单人验点 · 到罐点拾取，怪区补盾，雪地定点下落"
                            : "单人验点 · 不拾取，怪物区域允许罐边补盾，雪地指定位置允许下落攻击");
                    }
                    nav.VerifyStrategyAvatar = party.VerifyStrategyAvatarAsync;
                    overlay?.Begin(route, nav.Avatar);
                    report(route + " · 出战角色 " + nav.Avatar);
                    nav.SoloProgress = point =>
                    {
                        overlay?.Log(point);
                        stage(route + " · " + point + " · ");
                        report(route + " · " + nav.Avatar + " · " + point);
                    };
                }
                else nav.Rendezvous = point =>
                {
                    stage(route + "/" + point + " · ");
                    return meet(route + "/" + point);
                };
                nav.MoreSoloRoutes = job.Solo && i + 1 < paths.Length;
                diagnostic("route-" + route);
                nav.CollectArtifacts = async (token, returnToPot) =>
                {
                    stage(route + " 线拾取圣遗物 · ");
                    await party.PickupAsync(token, returnToPot, job.RideEvents ?
                        name => report("ride:item:" + name) : null);
                };
                if (!job.Solo || Environment.UserName.Equals("A3", StringComparison.OrdinalIgnoreCase))
                    nav.BeginLiftPickup = () => new PotParty.LiftPickup(party, shots, (name, stars) =>
                    {
                        string color = stars switch { 1 => "白色一星", 2 => "绿色二星", _ => "颜色待核" };
                        if (job.RideEvents) report("ride:item:" + name);
                        overlay?.Log($"获得 {name} · {color}");
                        report($"{route} · 获得 {name} · {color}");
                        shots?.MarkLoot($"got-{name}-{stars}");
                    });
                try { await nav.RunAsync(paths[i]); }
                catch (InvalidOperationException) when (job.Solo && nav.GuardedSolo &&
                    (nav.InspectionAvatarChanged || game.RevivedNearby) && !ct.IsCancellationRequested)
                {
                    game.RevivedNearby = false;
                    await RestoreAtStatueAsync();
                    throw new NavigationFailure("出战角色变化，已前往 99 明蕴镇神像，本轮未完成");
                }
                catch (InvalidOperationException ex) when (job.Solo && nav.ShelterOnFailure &&
                    !ct.IsCancellationRequested && ex.InnerException is NavigationFailure or TimeoutException)
                {
                    // A failed east approach leaves the party exposed to pursuers.
                    // User cancellation never starts another teleport.
                    await RestoreAtStatueAsync();
                    throw new NavigationFailure(ex.Message + " · 已回 99 神像，本轮未完成");
                }
                catch (InvalidOperationException) when (job.Solo && game.RevivedNearby && !ct.IsCancellationRequested)
                {
                    game.RevivedNearby = false;
                    nav.Avatar = await party.DeployedAvatarAsync(ct);
                    nav.GuardedSolo |= SeatNavigation.PreservesPotsFor(nav.Avatar);
                    if (inspectionAvatar != null && inspectionAvatar != nav.Avatar)
                        throw new NavigationFailure("复苏后出战角色变化，停止本轮保罐验点");
                    report(route + " · 已就近复苏，重试当前路线");
                    overlay?.Begin(route, nav.Avatar);
                    diagnostic("route-" + route);
                    await nav.RunAsync(paths[i]);
                }
                ct.ThrowIfCancellationRequested();
                diagnostic("route-end-" + route);
                if (job.Solo) report(route + " · 已完成");
                else
                {
                    // Pickup has stopped. Other sessions can take minutes to arrive.
                    game.SuspendCapture();
                    await meet(route + "/end");
                }
            }
            if (job.Rotation)
            {
                stage("退出本轮并核对单人世界 · ");
                diagnostic("pots-return");
                await party.EndRoundAsync(ct);
            }
        }
        catch
        {
            if (job.RideEvents && !ct.IsCancellationRequested && game.IsRemoteLoginPrompt())
            {
                await RemoteLogin(game);
                return;
            }
            shots?.Failed = true;
            throw;
        }
        finally
        {
            game.ReleaseAll();
            if (shots != null)
            {
                shots.Dispose();
                if (shots.WriteFailed && !ct.IsCancellationRequested) diagnostic("shots-failed");
            }
        }
    }
}
