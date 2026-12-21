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
        if (args is ["--list-ground" or "--plan-ground", ..]) return GroundRoutePlanner.Run(args);
        if (args is ["--measure-bgi", _, ..])
            return SeatNavigation.MeasureOriginals(args[1..]);
        if (args is ["--check-file-routes", var routeFolder, "--avatar", var avatar] && PotRoutes.ValidName(avatar))
            return BgiRouteAudit.Run(routeFolder, null, avatar: avatar, fileRoute: true);
        if (args is ["--check-file-routes", var onlyFolder])
            return BgiRouteAudit.Run(onlyFolder, null, fileRoute: true);
        if (args is ["--check-bgi" or "--check-file-routes", var directory, "--pack", var pack, var pin, .. var extra])
        {
            if (extra.Length != 0 && (extra is not ["--avatar", var name] || !PotRoutes.ValidName(name))) return 2;
            bool fileRoute = args[0] == "--check-file-routes";
            try { return BgiRouteAudit.Run(directory, null, new MapPack(pack, pin), extra.LastOrDefault() ?? "", fileRoute); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or ArgumentException or System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
            {
                Console.Error.WriteLine($"通用地图预检失败 · {error.GetType().Name}");
                return 1;
            }
        }
        if (args is ["--check-bgi", var folder, .. var options] && options.Length <= 1)
            return BgiRouteAudit.Run(folder, options.FirstOrDefault());
#if SOLO_MAP_REPLAY
        if (args is ["--verify-nav3d" or "--inspect-nav3d" or "--replay-nav3d" or "--trace-nav3d" or "--build-nav3d-map" or "--preview-nav3d", ..])
            return NavOffline.Run(args);
        if (args is ["--verify-cells", var cellDir]) return SeatNavigation.VerifyCells(cellDir);
        if (args is ["--bench-map", var dir, var variant]) return SeatNavigation.BenchMap(dir, variant);
        if (args is ["--probe-import" or "--probe-pans", var routesDir, var dataDir])
        {
            using var snapshot = SeatNavigation.BindImport(dataDir);
            return SeatNavigation.ProbeRoutes(routesDir, args[0]=="--probe-pans");
        }
        if (args is ["--probe-navigation", var probes]) return SeatNavigation.ProbeRoutes(probes);
        if (args is ["--probe-scene", var sceneRoot]) return SeatNavigation.ProbeScene(sceneRoot);
        if (args is ["--probe-minimap", var framesRoot]) return SeatNavigation.ProbeMinimap(framesRoot);
        if (args is ["--verify-overlap", var directoryOfCaptures])
        {
            Cv2.SetNumThreads(2);
            await SeatTeleport.VerifyOverlapsAsync(directoryOfCaptures);
            return 0;
        }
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
            await SeatNavigation.VerifyPotRecoveryAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "routes"));
            GroundRoutePlanner.Verify();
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
                await SeatNavigation.VerifyPotRecoveryAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "routes"));
                GroundRoutePlanner.Verify();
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
                using var data = ExecutionData.Bind(job);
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
                    using var shared = job.Coordinator == null ? null :
                        await SharedCompute.ConnectAsync(job.Coordinator, ct);
                    SharedCompute.Current = shared;
                    await RunAsync(job, Meet, Report, Entry, value => stage = value, DiagnosticStage,
                        value => reason = value, Consult, ct);
                    await Wire.Write(pipe, new Signal("done"), ct);
                }
                finally { SharedCompute.Current = null; lifetime.Cancel(); await pump; }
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
        NavigationFailure { ReasonCode: { } code } => code,
        NavigationFailure { Message: "当前 Windows 会话缺少 OCR 语言包" } => "ocr-unavailable",
        NavigationFailure { Message: "脱离墙面后未确认前进，停止持续按键" } => "wall-exit",
        NavigationFailure { Message: "路线攀爬超时，未确认翻过墙沿" } => "wall-timeout",
        NavigationFailure { Message: var message } when message.StartsWith("移动无进展", StringComparison.Ordinal) => "no-progress",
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
        NavigationFailure { Message: "重新定位后离路线过远，未确认可回线路径" } => "route-reach",
        NavigationFailure { Message: "回线时无法确认稳定地面与朝向" } => "route-unstable",
        NavigationFailure { Message: "松键后仍在移动，未确认停稳" } => "route-sliding",
        NavigationFailure { Message: "回线无进展，已松开按键" } => "route-stall",
        NavigationFailure { Message: "回线后偏移增大，已松开按键" } => "route-worse",
        NavigationFailure { Message: "反复偏离，三次回线后仍未稳定" } => "route-repeated",
        NavigationFailure { Message: "木架起跳位置或方向未确认，已停止" } => "rack-entry",
        NavigationFailure { Message: "木架正面分段起跳未确认，停止以免继续挤进夹缝" } => "rack-step",
        NavigationFailure { Message: "木箱落脚过深，取消第二跳" } => "rack-deep",
        NavigationFailure { Message: "木架下方连续出现积雪，未确认上架，停止绕行" } => "rack-snow",
        NavigationFailure { Message: "木架落点画面不可用，未确认上架" } => "rack-frame",
        NavigationFailure failure when failure.Message.StartsWith("移动无进展，两次", StringComparison.Ordinal) => "solo-blocked",
        NavigationFailure failure when failure.Message.StartsWith("移动无进展", StringComparison.Ordinal) => "motion-blocked",
        NavigationFailure { Message: "大角度转向后未能确认镜头方向，已停止后续动作" } => "camera-stall",
        NavigationFailure { Message: "重新定位后无法安全接回当前路段。" } => "pot-rejoin",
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
        if (job.IsWorldProbe)
        {
            stage("发车前检查游戏主界面 · ");
            diagnostic("game-check");
            report(await WorldPreflight.ProbeAsync(() => !Running("BetterGI"),
                () => Running("YuanShen", "GenshinImpact"), entry, ct));
            return;
        }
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
        SeatWaypoint[]? fileNodes = null;
        MapPack? filePack = null;
        using var preparedMap = new PreflightMap();
        bool needsAvatar = false;
        int checkingNode = 0;
        void InspectNode(int id) => checkingNode = id;
        NavigationFailure FileFailure(string code, string detail)
        {
            failureReason(code);
            stage(checkingNode > 0 ? $"BGI · 节点 {checkingNode} · 预检 · " : "BGI · 预检 · ");
            return new NavigationFailure(detail);
        }
        if (job.FileRoute is { } bytes)
        {
            try
            {
                var parsed = SeatRoute.ParseFile(bytes, "", out needsAvatar, InspectNode);
                if (parsed.Any(node => node.Action == "fight") != (job.Fight != null))
                    throw new NotSupportedException("战斗配置与路线不一致。");
                fileNodes = parsed;
                filePack = MapPack.TryForRoute(fileNodes, ct);
                if (filePack != null)
                {
                    try
                    {
                        using var loaded = filePack.OpenRouteMatcher(root);
                        SeatRoute.CheckFileMap(fileNodes, filePack.Teleports, loaded, ct, InspectNode);
                    }
                    catch (Exception ex) when (MapPack.IsUnavailable(ex))
                    {
                        ct.ThrowIfCancellationRequested();
                        filePack = null;
                    }
                }
                if (filePack == null)
                {
                    checkingNode = 0;
                    var catalog = new SeatTeleportCatalog(root);
                    var mini = preparedMap.Value = ExecutionData.SharedMap(2048) ?? new SeatMapFeatures(root, 2048);
                    SeatRoute.CheckFileMap(fileNodes, catalog, mini, ct, InspectNode);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ct.ThrowIfCancellationRequested();
                if (fileNodes != null) throw FileFailure("file-map", "请核对传送点、地图层及所需地图分块");
                throw ex is NotSupportedException
                    ? FileFailure("file-action", "路线动作、移动方式或扩展参数尚不支持")
                    : FileFailure("file-route", "请核对路线 JSON、坐标和动作参数");
            }
        }
        var paths = guest || job.TestGuest || fileNodes != null ? [] : job.Routes.Select(id => ExecutionData.PotPath(root, id)).ToArray();
        foreach (var path in paths) SeatRoute.Read(path, job.Avatar);
        if (guest && job.ModuleScript == null) new GuestScriptAssets(root).ReadSource();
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
        bool restart = running && job.RestartGuest;
        if (restart && (!guest || job.ModuleScript == null || !GuestDispatch.Accepts(GuestDispatch.Script, job)))
            throw new InvalidDataException();
        bool launching = !running || restart;
        if (launching && string.IsNullOrWhiteSpace(job.GamePath))
        {
            stage("请先打开原神或绑定原神位置 · ");
            failureReason(restart ? "game-path-invalid" : "game-missing");
            throw new FileNotFoundException();
        }
        var beforeStart = GameWindow.LastInputTick();
        if (launching)
        {
            stage("请检查绑定的原神位置 · ");
            diagnostic("game-path");
            failureReason("game-path-invalid");
            string path = GameExecutable.Validate(job.GamePath!);
            failureReason(null);
            if (restart)
            {
                stage("小号占位发车前重启原神 · ");
                failureReason("guest-restart");
                await GameWindow.CloseForGuestRestartAsync(path, () => !Running("BetterGI"),
                    () => meet(GuestDispatch.RestartScript), diagnostic, ct);
                diagnostic("guest-exited");
                failureReason(null);
            }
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
            // The launch queue may have taken a long time. Start watching for input now,
            // including when the game appeared while we were waiting.
            beforeStart = GameWindow.LastInputTick();
            if (!Running("YuanShen", "GenshinImpact"))
            {
                using var gameProcess = Process.Start(new ProcessStartInfo(GameExecutable.Validate(path))
                    { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! })
                    ?? throw new InvalidOperationException();
                diagnostic(GameWindow.TryGrantForeground(gameProcess, beforeStart, ct)
                    ? "game-foreground-granted" : "game-foreground-pending");
            }
            else if (restart)
            {
                failureReason("guest-restart");
                throw new InvalidOperationException("重启期间出现了其他原神实例。");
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
        }, ct, () => !Running("BetterGI"), consult, soloRecovery: job.Solo && !job.ExitOnly,
           remoteLogin: job.RideEvents ? RemoteLogin : null, beforeStart: beforeStart);
        // Only capture the verified game window after login, never the desktop or credentials.
        using var shots = job.Solo && job.SaveScreenshots ? new DebugShots() : null;
        if (shots is { Folder: { } screenshotFolder })
        {
            game.Shots = shots;
            diagnostic("shots-start-path");
            report(DebugScreenshotPath.SharedNotice + Path.GetFileName(screenshotFolder));
            var notify = diagnostic;
            diagnostic = code =>
            {
                // Resume already marks the exact pre-input frame.
                if (!code.StartsWith("resume-", StringComparison.Ordinal)) shots.Stage(code);
                notify(code);
            };
        }
        using var nav = new SeatNavigation(root, game, ct)
            { Diagnostic = diagnostic, Shots = shots, FileMap = filePack, PreflightMap = preparedMap.Take() };
        nav.FullPotSync = job.Rotation;
        try
        {
            using var party = new PotParty(game);
            if (job.Solo || fileNodes != null) nav.StrategyParty = party;
            async Task PrepareAsync(string label, bool probe)
            {
                diagnostic("prepare-world");
                void Step(string message)
                {
                    stage(label + " · " + message + " · ");
                    if (!guest) report(label + " · " + message);
                }
                Step("核对当前世界");
                bool checkAccess = probe && (!job.Solo || job.ExitOnly);
                bool exited = await party.VerifySoloAsync(ct, Step, checkAccess);
                ct.ThrowIfCancellationRequested();
                if (checkAccess || exited) entry("已确认单人世界，世界权限为确认后可加入");
                else if (probe) entry("已确认单人世界");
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
                await js.RunAsync(job.Settings, job.Seat, report, diagnostic, job.Watch, job.ModuleScript, job.MatchImage, failureReason);
                return;
            }
            if (fileNodes != null)
            {
                await PrepareAsync("BGI", true);
                await party.VerifyRoundAccountAsync(job.Self, ct);
                if (needsAvatar) nav.Avatar = await party.DeployedAvatarAsync(ct);
                if (job.Fight != null)
                {
                    var lineup = await party.StrategyPartyAsync(ct);
                    nav.PrepareFight(job.Fight,lineup.Active,lineup.Members);
                }
                diagnostic("route-file");
                nav.FileRouteMessage = message => report("BGI · 路线提示 · " + message);
                nav.SoloProgress = point => { stage("BGI · " + point + " · "); report("BGI · " + point); };
                await nav.RunFileAsync(fileNodes);
                ct.ThrowIfCancellationRequested();
                diagnostic("route-file-end");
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
                    await nav.RunAsync(testRoutes[i].Path, job.Solo && job.MavuikaTravel);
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
            report("盗罐 · 使用原版 BGI 路线和通用导航");
            if (!job.Solo)
            {
                await PrepareAsync("联机盗罐", true);
                stage("核对盗罐账号 · ");
                diagnostic("pots-account");
                await party.VerifyRoundAccountAsync(job.Self, ct);
                if (job.Rotation)
                    await party.PreparePartyAsync(job.TeamName, job.Avatar, PartyProgress, ct);
                else
                {
                    // A local preset is explicit, even if the current party already has the requested avatar.
                    await party.PreparePartyAsync(job.TeamName, "", PartyProgress, ct);
                    await party.SelectActiveAvatarAsync(job.Avatar, PartyProgress, ct);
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
                await party.AssembleAsync(job.Self, job.Host, job.Members, ct, job.PotRoleImages);
                // In a full party the only local slot is already active. Verify it before releasing the group.
                await party.SelectActiveAvatarAsync(job.Avatar, PartyProgress, ct);
                game.SuspendCapture();
                await meet("party");
                diagnostic("pots-party-ready");
            }
            for (int i = 0; i < paths.Length; ++i)
            {
                string route = job.Routes[i];
                stage(route + " 线传送 · ");
                if (job.Solo)
                {
                    await PrepareAsync(route, i == 0);
                    if (game.NeedsStatue) await RestoreAtStatueAsync();
                    nav.Avatar = await party.DeployedAvatarAsync(ct);
                    report(route + " · 出战角色 " + nav.Avatar);
                    nav.SoloProgress = point =>
                    {
                        stage(route + " · " + point + " · ");
                        report(route + " · " + (nav.TravelAvatar ?? nav.Avatar) + " · " + point);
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
                nav.BeginLiftPickup = () => new PotParty.LiftPickup(party, shots, (name, stars) =>
                    {
                        string color = stars switch { 1 => "白色一星", 2 => "绿色二星", _ => "颜色待核" };
                        if (job.RideEvents) report("ride:item:" + name);
                        nav.Overlay?.Log($"获得 {name} · {color}");
                        report($"{route} · 获得 {name} · {color}");
                        shots?.MarkLoot($"got-{name}-{stars}");
                    });
                nav.PotRestartProgress = message =>
                {
                    stage(route + " · " + message + " · ");
                    report(route + " · " + message);
                };
                nav.VerifyPotRestart = async token =>
                {
                    await party.VerifyPotRestartAsync(job.Solo, job.Self, token);
                    if (!job.Solo || !game.RevivedNearby) return;
                    game.RevivedNearby = false;
                    nav.Avatar = await party.DeployedAvatarAsync(token);
                    report(route + " · 已就近复苏，继续当前路线");
                };
                await nav.RunAsync(paths[i], job.Solo && job.MavuikaTravel);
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
