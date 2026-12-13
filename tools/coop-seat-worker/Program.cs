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
        if (args.Length > 0 && args[0] is "--verify" or "--verify-map") Cv2.SetNumThreads(2);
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
        NavigationFailure failure when failure.Message.StartsWith("窗口采集失败 0x", StringComparison.Ordinal) => "capture-failed",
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
        using var game = await WorldEntry.WaitAsync(launching, value =>
        {
            stage(value + " · ");
            entry(value);
        }, ct, consult);
        using var nav = new SeatNavigation(root, game, ct);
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
                await js.RunAsync(job.Settings, job.Seat, report, job.Watch);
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
                    await nav.RunAsync(testRoutes[i].Path);
                }
                stage(id + " 占位终点核对 · ");
                var end = testRoutes[^1];
                var (x, y) = await nav.PositionAsync();
                if (!double.IsFinite(x) || !double.IsFinite(y) || double.Hypot(x - end.X, y - end.Y) > 25)
                    throw new InvalidOperationException();
                report($"{id} · 已确认占位终点");
            }
            if (job.TestGuest) return;
            if (!job.Solo)
            {
                await PrepareAsync("联机盗罐", true);
                if (job.Rotation)
                {
                    stage("核对盗罐账号 · ");
                    diagnostic("pots-account");
                    await party.VerifyRoundAccountAsync(job.Self, ct);
                    stage("选择队伍和角色 · ");
                    diagnostic("pots-team");
                    await party.SelectTeamAsync(job.TeamName, job.Avatar, ct);
                }
                stage("等待队员 · ");
                diagnostic("pots-wait");
                game.SuspendCapture();
                await meet("ready");
                stage("核对目标房主与队伍 · ");
                diagnostic("pots-party");
                await party.AssembleAsync(job.Self, job.Host, job.Members, ct);
                if (job.Rotation) await party.SelectActiveAvatarAsync(job.Avatar, ct);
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
                    if (i == 0) await party.SelectTeamAsync(job.TeamName, job.Avatar, ct);
                    nav.SoloProgress = point =>
                    {
                        stage(route + " · " + point + " · ");
                        report(route + " · " + point);
                    };
                }
                else nav.Rendezvous = point =>
                {
                    stage(route + "/" + point + " · ");
                    return meet(route + "/" + point);
                };
                diagnostic("route-" + route);
                nav.CollectArtifacts = route == "99" ? null : async token =>
                {
                    stage(route + " 线拾取圣遗物 · ");
                    await party.PickupAsync(token);
                };
                await nav.RunAsync(paths[i]);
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
        finally { game.ReleaseAll(); }
    }
}
