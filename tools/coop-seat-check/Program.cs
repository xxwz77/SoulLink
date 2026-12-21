using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using SoulLink.CoopSeat;
using SoulLink.Plugins.CoopDogfood;
using SoulLink.Services;

namespace SoulLink.Plugins.GameAutomation;

public sealed partial class GameAutomation
{
    private static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("Offline check failed.");
    }

    private sealed class TestWorker : IDesktopSessionWorker
    {
        public bool ExperimentalEnabled => false;
        public Action? BeforeRecheck { get; set; }
        public TaskCompletionSource Busy { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task RunAsync(string id, Func<bool> authorized, Func<Stream, CancellationToken, Task> communicate, CancellationToken ct)
        {
            Check(authorized());
            if (BeforeRecheck is { } revoke)
            {
                revoke();
                Check(!authorized());
                throw new OperationCanceledException();
            }
            Busy.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--verify-journal"]) return VerifyJournal().GetAwaiter().GetResult();
        var plugin = new GameAutomation();
        const string userMessage = "SoulLink.GameAutomation.UserMessage";
        var stalled = new WorkerFailure("3P · 第 1/1 段 · 节点 1/7 · 换起点重拖 · 连续两次拖动后地图未移动");
        Check(stalled.Data[userMessage] as string == "3P · 节点 1/7 · 连续两次拖动后地图未移动");
        Check(new WorkerFailure("原神启动 · InvalidOperationException").Data[userMessage] as string == "原神启动");
        Check(new WorkerFailure("3P · 核对当前世界 · 队伍标识不稳定或有冲突").Data[userMessage]
            as string == "3P · 队伍标识不稳定或有冲突");
        var binding = new TestWorker();
        plugin.BindWorker(binding);
        plugin.Start();
        var preview = plugin.CreateLobbyView();
        plugin.SetLobbyViewActive(preview, false);
        Check(plugin.CreateLobbyView() == preview);
        plugin.VerifyModes();
        Check(plugin.GetService(typeof(Func<string, bool>)) is Func<string, bool> supports && supports(Job.EnsureWorld));
        foreach (bool authorized in new[] { true, false })
        {
            try
            {
                _ = plugin.ExecuteAsync("one", Job.EnsureWorld, authorized ? "{}" : "", _ => { }, () => authorized, default);
                throw new InvalidDataException("Invalid world probe was accepted.");
            }
            catch (UnauthorizedAccessException) { }
        }
        var job = new Job("", 0, "", "", "", [], "万叶", ["07"], null);
        var guest = job with { Seat = 2 };
        Check(GuestDispatch.Accepts(GuestDispatch.V2, guest) &&
            plugin.GetService(typeof(Func<string, bool>)) is Func<string, bool> offers && offers(GuestDispatch.V2));
#if !LEGACY_EXECUTOR_HOST
        Check(plugin.GetService(typeof(Func<string, bool>)) is Func<string, bool> tasks &&
            tasks(GuestDispatch.Script) && tasks(GuestDispatch.RestartScript));
        var scripted = new Job("", 2, "{}", "100000002", "", [], "", [], null, NotifyLaunch: true);
        Check(GuestDispatch.Accepts(GuestDispatch.Script, scripted));
        Check(!System.Text.Json.JsonSerializer.Serialize(scripted).Contains("RestartGuest"));
        Check(plugin.RunAsync("one", scripted with { RestartGuest = true }, null, _ => { }, () => true, default)
            .Exception?.InnerException is InvalidDataException);
        foreach (var op in new[] { GuestDispatch.V2, GuestDispatch.Script, GuestDispatch.RestartScript })
        {
            try
            {
                _ = plugin.ExecuteAsync("one", op, System.Text.Json.JsonSerializer.Serialize(scripted with { ModuleScript = [1] }),
                    _ => { }, () => true, default);
                throw new Exception("Caller script was accepted.");
            }
            catch (InvalidDataException) { }
        }
#endif
        bool current = true;
        binding.BeforeRecheck = () => current = false;
        var revoked = plugin.RunAsync("one", guest, null, _ => throw new InvalidDataException(), () => current, default);
        Check(!current && revoked.IsCanceled);
        binding.BeforeRecheck = null;
        Console.WriteLine("Guest V2 authorization revocation canceled the job without a guest event.");
        using var stop = new CancellationTokenSource();
        Task StartTask() => plugin.RunAsync("one", job, null, _ => { }, () => true, stop.Token);
        var work = plugin.ExecuteAsync("one", Job.EnsureWorld, "", _ => { }, () => true, stop.Token);
        Check(binding.Busy.Task.IsCompletedSuccessfully && !plugin.TrySuspendForUpdate());
        Check(StartTask().Exception?.InnerException is InvalidOperationException);
        stop.Cancel();
        try { work.GetAwaiter().GetResult(); throw new InvalidDataException(); } catch (OperationCanceledException) { }
        Check(plugin.TrySuspendForUpdate());
        plugin.StopAsync().GetAwaiter().GetResult();
        plugin.ResumeAfterFailedUpdate();
        plugin.Start();
        using var restarted = new CancellationTokenSource();
        work = plugin.RunAsync("one", job, null, _ => { }, () => true, restarted.Token);
        Check(!work.IsCompleted && !plugin.TrySuspendForUpdate());
        Check(!binding.ExperimentalEnabled);
        plugin.SetLobbyViewActive(preview, true);
        Check(StartTask().Exception?.InnerException is InvalidOperationException);
        plugin.StopAsync().GetAwaiter().GetResult();
        Check(work.IsCanceled);
        Console.WriteLine("view preview, busy, cancellation, restart and operation without Experimental passed");
        VerifyStandbyInterlock().GetAwaiter().GetResult();
        VerifySync().GetAwaiter().GetResult();
        if (args.Length > 0)
        {
            VerifyPipe(args[0], false).GetAwaiter().GetResult();
            VerifyPipe(args[0], true).GetAwaiter().GetResult();
        }
        if (args.Length > 1) VerifyQueue(args[1]).GetAwaiter().GetResult();
        if (args.Length > 2) VerifyPackage(args[2]);
        return 0;
    }

    private static async Task<int> VerifyJournal()
    {
        var root = Directory.CreateTempSubdirectory("SoulLink-ExecutionLog-");
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root.FullName);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root.FullName, "config.json"));
        ApplicationLog.Configure(root.FullName);
        var store = typeof(RunRecordStore);
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var parser = store.Assembly.GetType("SoulLink.Services.BgiLogParser", true)!;
        var body = parser.GetMethod("Body", flags)!;
        var group = parser.GetMethod("TryGroupEvent", flags)!;
        var job = new Job("", 0, "", "", "", [], "万叶", ["07", "08"], null, Solo: true);
        try
        {
            foreach (var index in new[] { 2, 3, 4 })
            {
                foreach (bool positioned in new[] { true, false })
                {
                    string id = $"guest-{index}-{positioned}";
                    var records = new ExecutionRecords(id, job with { Seat = 2, Solo = false, Routes = [] }, id, "session-1");
                    records.Begin();
                    records.Diagnostic("guest-script");
                    records.Diagnostic($"guest-leg-start-{index}-1");
                    records.Diagnostic($"guest-leg-end-{index}-1");
                    if (positioned) records.Phase("guest-positioned", ExecutionDiagnostics.Phase("guest-positioned")!);
                    records.Persist("Finished", "测试", null);
                    await RunRecordStore.FlushAsync();
                    var saved = await RunRecordStore.FindRunAsync("game-automation/" + id);
                    Check(saved?.State == (positioned ? "Finished" : "Interrupted"));
                }
            }
            Console.WriteLine("2P/3P/4P single-leg tasks require confirmed positioning.");
            foreach (string status in new[] { "Finished", "Stopped", "Failed", "Interrupted" })
            {
                var records = new ExecutionRecords(status, job, status, "session-1");
                records.Begin();
                foreach (string code in new[] { "route-07", "node-1", "resume-387", "route-end-07", "route-08", "node-1" })
                {
                    records.Diagnostic(code);
                    if (ExecutionDiagnostics.Phase(code) is { } description) records.Phase(code, description);
                }
                if (status == "Finished") records.Diagnostic("route-end-08");
                records.Persist(status == "Interrupted" ? "Finished" : status, "测试", null);
                await RunRecordStore.FlushAsync();
                var run = await RunRecordStore.FindRunAsync("game-automation/" + status);
                Check(run?.State == status && run.SrcFileStart.Length > 0);
                var routes = await RunRecordStore.QueryRoutesAsync(run!.RunId);
                var rows = (await RunRecordStore.QueryRawEventsAsync(status, run.SrcFileStart)).OrderBy(row => row.LineNo).ToArray();
                Check(routes.Count == 2 && routes.All(row => row.SrcFile == run.SrcFileStart));
                var texts = rows.Select(row => (string)body.Invoke(null, [row.RawText])!).ToArray();
                Check(texts.Count(line => line == "执行路线节点 1") == 2 &&
                      texts.Count(line => line.Contains("387 毫秒")) == 1 &&
                      texts.Count(line => line.Contains("开始执行地图追踪任务")) == 2 &&
                      texts.Count(line => line.Contains("脚本执行结束")) == (status == "Finished" ? 2 : 1));
                foreach (var text in new[] { texts[0], texts[^1] })
                    Check((bool)group.Invoke(null, [text, 0, null])!);
                var read = store.GetMethod("ReadRunLogAsync", flags)!;
                var page = (Task)read.Invoke(null, [status, run.RunId, null, rows[0].SourceDay,
                    run.SrcFileStart, run.StartAtMs, run.EndAtMs!.Value + 1, 0, 100, null, Type.Missing])!;
                await page;
                object result = page.GetType().GetProperty("Result")!.GetValue(page)!;
                var items = (System.Collections.IEnumerable)result.GetType().GetProperty("Items")!.GetValue(result)!;
                Check(items.Cast<object>().Count() == texts.Length);
                Console.WriteLine($"{status}: {rows.Length} events, two routes, parser and history passed.");
            }
        }
        finally
        {
            await (Task)store.GetMethod("ShutdownAsync", flags)!.Invoke(null, null)!;
            try { root.Delete(true); } catch (IOException) { }
        }
        return 0;
    }

    private static async Task VerifyStandbyInterlock()
    {
        var locks = new StandbyInterlock();
        var guest = locks.For("guest");
        long generation = guest.Generation;
        using (await guest.DispatchAsync(default)) Check(guest.TryClose(generation) == null);
        Check(guest.TryClose(generation) == null);
        generation = guest.Generation;
        var exit = guest.TryClose(generation) ?? throw new InvalidOperationException();
        var launch = guest.DispatchAsync(default);
        Check(!guest.Idle(generation) && !launch.IsCompleted);
        using (await locks.For("other").DispatchAsync(default)) Check(!launch.IsCompleted);
        exit.Dispose();
        using (await launch.WaitAsync(TimeSpan.FromSeconds(2))) Check(guest.TryClose(guest.Generation) == null);
        Check(guest.TryClose(generation) == null);
        using var next = guest.TryClose(guest.Generation);
        Check(next != null);
        Console.WriteLine("Standby close, stale reply, concurrent dispatch and independent account checks passed.");
    }

    // Use the actual independently built co-op module without referencing its private types at compile time.
    private static async Task VerifyQueue(string assemblyPath)
    {
        var type = Assembly.LoadFrom(Path.GetFullPath(assemblyPath))
            .GetType("SoulLink.Plugins.CoopDogfood.CoopLaunchSettings", true)!;
        // Exercise the real module's reason reader across the separately compiled plugin boundary.
        var read = type.Assembly.GetType("SoulLink.CoopSeat.ExecutionDiagnostics", true)!
            .GetMethod("ProbeFailure", BindingFlags.Static | BindingFlags.NonPublic);
        if (read != null)
        {
            const string legacy = "发车前检查游戏主界面 · 绑定的原神窗口已关闭或不在前台";
            var failure = new WorkerFailure(legacy, "window-minimized");
            Check((string?)read.Invoke(null, [failure, false]) == ExecutionDiagnostics.Reason("window-minimized"));
            Check(((string?)read.Invoke(null, [new WorkerFailure(legacy), false]))?.Contains("前台") == true);
            Check(!new WorkerFailure(legacy, "unreviewed").Data.Contains(ExecutionDiagnostics.ProbeFailureKey));
            Console.WriteLine("World preflight failure handoff and legacy worker fallback passed.");
        }
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var root = Directory.CreateTempSubdirectory("queue-");
        var dir = root.CreateSubdirectory("coop-wait-room");
        var file = Path.Combine(dir.FullName, "launch-settings.json");
        try
        {
            object Queue(bool enabled)
            {
                File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { Enabled = enabled, Seconds = 1 }));
                var settings = Activator.CreateInstance(type, flags, null, [root.FullName], null)!;
                return type.GetProperty("Queue", flags)!.GetValue(settings)!;
            }
            static Func<CancellationToken, Task<IDisposable>> Bind(object queue, string method) =>
                queue.GetType().GetMethod(method, flags, [typeof(CancellationToken)])!
                    .CreateDelegate<Func<CancellationToken, Task<IDisposable>>>(queue);
            File.WriteAllText(file, """{"Enabled":true,"Seconds":1,"CloseGameByAccount":{"first":true}}""");
            object Load() => Activator.CreateInstance(type, flags, null, [root.FullName], null)!;
            object? Read(string account) => type.GetMethod("RecoveryFor", flags)!.Invoke(Load(), [account]);
            bool Close(string account) => (bool)type.GetMethod("CloseGameBeforeLaunch", flags)!.Invoke(Load(), [account])!;
            var recovery = type.GetNestedType("Recovery", BindingFlags.NonPublic)!;
            var defaults = Activator.CreateInstance(recovery, false, false);
            Check(Close("first") && !Close("second") && Read("first") == null && Equals(Read("second"), defaults));
            bool Restart(string id, bool standby) => (bool)type.GetMethod("RestartGuest", flags)!.Invoke(Load(), [id, standby])!;
            void SetRestart(string id, bool standby, bool value) =>
                type.GetMethod("SaveGuestRestart", flags)!.Invoke(Load(), [id, standby, value]);
            Check(Restart("first", false) && !Restart("first", true) && !Restart("second", false));
            SetRestart("second", true, true);
            Check(Restart("second", true) && !Restart("second", false) && Equals(Read("second"), defaults));
            SetRestart("first", false, false);
            Check(!Close("first") && !Restart("first", false) && Restart("second", true));
            SetRestart("first", false, true);
            SetRestart("second", true, false);
            Check(!Restart("second", true) && Close("first") && !Restart("first", true));
            Console.WriteLine("Small-account departure preferences and independent standby restart passed.");
            type.GetMethod("SaveDeparture", flags)!.Invoke(Load(), ["second", false, null]);
            Check(!Close("second") && Read("second") == null && Equals(Read("third"), defaults));
            var policy = Activator.CreateInstance(recovery, true, false);
            type.GetMethod("SaveDeparture", flags)!.Invoke(Load(), ["second", false, policy]);
            Check(Close("first") && !Close("second") && Equals(Read("second"), policy));
            type.GetMethod("SaveDeparture", flags)!.Invoke(Load(), ["second", true, null]);
            Check(Close("first") && Close("second") && Read("second") == null);
            File.Delete(file);
            Check(!Close("first") && Equals(Read("first"), defaults));
            Console.WriteLine("Legacy defaults, per-account recovery and close-game modes passed");
            await VerifyGuestCycles(Load());
            var queue = Queue(true);
            var launch = Bind(queue, "WaitForGameAsync");
            var old = Bind(queue, "WaitAsync");
            using var stop = new CancellationTokenSource();
            using var first = await launch(default);
            var cancelled = launch(stop.Token);
            stop.Cancel();
            try { using var invalid = await cancelled; throw new InvalidDataException(); }
            catch (OperationCanceledException) { }
            var waiting = old(default);
            Check(!waiting.IsCompleted);
            var time = Stopwatch.StartNew();
            first.Dispose();
            using var second = await waiting.WaitAsync(TimeSpan.FromSeconds(4));
            Check(time.ElapsedMilliseconds >= 980);
            second.Dispose();
            using var third = await launch(default).WaitAsync(TimeSpan.FromSeconds(4));
            Check(time.ElapsedMilliseconds >= 1960);
            var immediate = Bind(Queue(false), "WaitForGameAsync");
            using var a = await immediate(default);
            using var b = await immediate(default).WaitAsync(TimeSpan.FromMilliseconds(250));
            Console.WriteLine($"shared dispatch queue, cancelled waiter, disabled spacing passed ({time.ElapsedMilliseconds} ms)");
        }
        finally { File.Delete(file); dir.Delete(); root.Delete(); }
    }

    private static void VerifyPotRoleImages(Job solo, Job member)
    {
        static byte[] Png(int width, int height)
        {
            var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(width, height, 96, 96,
                System.Windows.Media.PixelFormats.Gray8, null, new byte[width * height], width);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var output = new MemoryStream();
            encoder.Save(output);
            return output.ToArray();
        }
        static bool Accepts(Job job, string uid, byte[] image) =>
            PotRoutes.ValidJob(job with { PotRoleImages = new() { [uid] = image } });

        var host = member with { Self = member.Host };
        var png = Png(160, 32);
        var guests = host.Members.Where(uid => uid != host.Self).ToDictionary(uid => uid, _ => png);
        Check(PotRoutes.ValidJob(host with { PotRoleImages = guests }));
        Check(Accepts(member, member.Host, png));
        Check(Accepts(member with { Rotation = true }, member.Host, png));
        Check(!Accepts(host, host.Self, png) && !Accepts(host, "100000099", png));
        Check(!Accepts(member, member.Self, png) && !Accepts(member, member.Members[2], png));
        Check(!Accepts(solo, member.Host, png));
        Check(!Accepts(member, member.Host, Png(641, 32)) && !Accepts(member, member.Host, Png(160, 257)));
        var oversized = new byte[131073];
        png.CopyTo(oversized, 0);
        Check(!Accepts(member, member.Host, oversized));
        var badHeader = png.ToArray();
        badHeader[0] = 0;
        Check(!Accepts(member, member.Host, badHeader));
        Console.WriteLine("Pot nickname templates passed peer UID, solo exclusion, size and PNG header checks.");
    }

    private void VerifyModes()
    {
        var job = new Job("", 0, "", "100000001", "", [], "万叶", ["10"], null, true);
        Check(PotRoutes.ValidJob(job) && PotRoutes.ValidJob(job with { Routes = ["07", "09", "10"] }));
        var noUid = job with { Self = "" };
        Check(PotRoutes.ValidJob(noUid) && PotRoutes.ValidGroup(new Dictionary<string, Job> { ["local"] = noUid }));
        Check(!PotRoutes.ValidJob(noUid with { Solo = false }) && !PotRoutes.ValidJob(noUid with { TestGuest = true }));
        Check(!PotRoutes.ValidQueue(new Dictionary<string, Job> { ["queue"] = noUid with { Solo = false } }));
        Check(!PotRoutes.ValidJob(noUid with { Self = "1" }) && !PotRoutes.ValidJob(noUid with { Rotation = true }));
        Check(!PotRoutes.ValidJob(job with { Routes = ["99"] }));
        Check(!PotRoutes.ValidJob(job with { Members = ["100000001"] }));
        Check(!PotRoutes.ValidJob(job with { Host = "100000001" }));
        Check(!PotRoutes.ValidJob(job with { Routes = ["08", "07"] }));
        Check(!PotRoutes.ValidJob(job with { Solo = false }));
        var party = job with { Routes = ["08"], Solo = false, Self = "100000001", Host = "100000002",
            Members = ["100000002", "100000001", "100000003", "100000004"] };
        Check(PotRoutes.ValidJob(party) && !PotRoutes.ValidJob(party with { Host = "" }) &&
            !PotRoutes.ValidJob(party with { Members = ["100000001", "100000002", "100000003"] }));
        VerifyPotRoleImages(job, party);
        var local = party.Members.ToDictionary(uid => uid, uid => party with { Self = uid, Avatar = "" });
        Check(!PotRoutes.ValidGroup(local));
        foreach (var avatar in new[] { "万叶", "枫原万叶", "琴" })
        {
            local[party.Self] = party with { Avatar = avatar };
            Check(PotRoutes.ValidGroup(local) == (avatar != "琴"));
        }
        Check(PotRoutes.ValidQueue(new Dictionary<string, Job> {
            ["one"] = job with { Solo = false, Avatar = "", Routes = ["07"] } }));
        Check(GetService(typeof(RunMatchedV1)) is RunMatchedV1);
        var rotation = party with { Rotation = true, TeamName = "小队", Avatar = "行秋", Members = ["100000002", "100000001"] };
        Check(PotRoutes.ValidJob(rotation) && PotRoutes.ValidJob(rotation with { TeamName = "" }) &&
            !PotRoutes.ValidJob(rotation with { TeamName = " " }) &&
            !PotRoutes.ValidJob(rotation with { Members = ["100000001", "100000001"] }));
        Check(!PotRoutes.ValidGroup(new Dictionary<string, Job> { ["one"] = rotation with { Solo = true, Host = "", Members = [] } }));
        Check(GetService(typeof(Func<string,bool>)) is Func<string,bool> feature && feature(PotRoutes.RotationV2));
        var seat = job with { Avatar = "", Routes = ["2P", "3P", "4P"], TestGuest = true };
        Check(PotRoutes.ValidJob(seat with { ExitOnly = true, Routes = [] }) &&
            !PotRoutes.ValidJob(seat with { ExitOnly = true }) && !PotRoutes.ValidJob(party with { ExitOnly = true }));
        Check(PotRoutes.ValidJob(seat) && !PotRoutes.ValidJob(seat with { Solo = false }) &&
            !PotRoutes.ValidJob(seat with { Routes = ["3P", "2P"] }) && !PotRoutes.ValidJob(seat with { Self = "" }) &&
            !PotRoutes.ValidJob(seat with { Routes = ["07"] }) && !PotRoutes.ValidJob(seat with { Routes = [] }));
        Check(GetService(typeof(RunRoutesV1)) is RunRoutesV1 && GetService(typeof(string)) == null);
        var legacy = System.Text.Json.JsonSerializer.Deserialize<GameConfig>("""{"Uid":"100000001","Avatar":"琴","GamePath":"test"}""");
        Check(legacy is { Avatar: "琴", GamePath: "test", SoloUid: "" } &&
            !System.Text.Json.JsonSerializer.SerializeToElement(legacy).TryGetProperty("Uid", out _));
        Check(PotRoutes.ValidGroup(new Dictionary<string, Job>
            { ["one"] = job with { Avatar = "琴", Routes = ["07"] } }));
        var image = System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96,
            System.Windows.Media.PixelFormats.Gray8, null, new byte[1], 1);
        RouteRole[] roles = [new("one", "A", "测试甲", "100000001", image, "万叶", "甲队"), new("two", "B", "测试乙", "100000002", null, "万叶", "乙队")];
        static IEnumerable<FrameworkElement> Items(Panel root)
        {
            foreach (FrameworkElement item in root.Children)
            {
                yield return item;
                if (item is Panel child) foreach (var nested in Items(child)) yield return nested;
            }
        }
        foreach (var guest in new[] { false, true })
        {
            var panel = new RoutePanel(guest);
            Dictionary<string, Job>? received = null;
            panel.Run = (jobs, _, _) => { received = jobs; return Task.CompletedTask; };
            panel.Match = (jobs, _, _) => { Check(PotRoutes.ValidQueue(jobs)); received = jobs; return Task.CompletedTask; };
            panel.SetRole(roles[0]);
            Button Button(string text) => Items(panel).OfType<Button>().Single(b => Equals(b.Content, text));
            bool Displayed(FrameworkElement item)
            {
                for (FrameworkElement? current = item; current != null; current = current.Parent as FrameworkElement)
                    if (current.Visibility != Visibility.Visible) return false;
                return true;
            }
            void Click(string text) => Button(text).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            var start = guest ? "开始占位调试" : "开始调试";
            if (!guest)
            {
                var fixedRoom = new PotRoom(new string('a', 32), ["100000001", "100000002", "100000003", "100000004"],
                    [], ["08"], "waiting", 0, 4, true, false, 0, 0, null, null, []);
                var privateRoom = fixedRoom with { MainUids = ["100000001"], AltUids = ["100000002"], Capacity = 2 };
                Check(fixedRoom.Hosts.Length == 4 && privateRoom.Hosts.SequenceEqual(["100000002"]));
                int requests = 0;
                panel.Rooms = (_, _) =>
                {
                    ++requests;
                    return Task.FromResult(new[] { fixedRoom with { Id = null, Participants = [new("100000003", "行秋")] }, fixedRoom, privateRoom });
                };
                panel.RefreshVisibleRooms(default);
                panel.RefreshVisibleRooms(new CancellationToken(true));
                Check(requests == 1 && Items(panel).OfType<TextBlock>().Any(t => Displayed(t) && t.Text.Contains("行秋")));
                Check(Displayed(Button("手动上线")) && !Displayed(Button("保存角色配置")) &&
                    !Items(panel).Where(Displayed).Any(t => t is TextBox or CheckBox));
                var roomBox = Items(panel).OfType<ListBox>().Single();
                roomBox.SelectedIndex = 2;
                Check(panel.SelectedRoom == privateRoom);
                Check(Items(panel).OfType<TextBlock>().Any(t => Displayed(t) && t.Text.Contains("100000002")));
                panel.SelectPage(RoutePanel.Page.Configuration);
                Check(!Displayed(roomBox) && !Displayed(Button("手动上线")) && Displayed(Button("保存角色配置")));
                var fields = Items(panel).Where(Displayed).OfType<TextBox>()
                    .Select(System.Windows.Automation.AutomationProperties.GetName).ToArray();
                Check(fields.Length == 3 && fields.Contains("队伍名（可选）") && fields.Contains("出战角色（可选）") &&
                    fields.Contains("昵称模板对应的游戏 UID") &&
                    Items(panel).Where(Displayed).OfType<CheckBox>().All(c => !c.IsEnabled));
                bool saved = false;
                panel.SavePlan = (jobs, room) => saved = jobs["one"].TeamName == "甲队" && room == privateRoom.Id;
                Click("保存角色配置");
                Check(saved);
                panel.SelectPage(RoutePanel.Page.Match);
                Click("手动上线");
                Check(received?.Count == 1 && !received["one"].Solo && received["one"].Members.Length == 0 &&
                    received["one"].Rotation && received["one"].Routes.SequenceEqual(["08"]));
                Click("返回公共厅");
                Check(panel.SelectedRoom == null);
                received = null;
                panel.SelectPage(RoutePanel.Page.Rooms);
                Check(!Displayed(Button("手动上线")));
                panel.SelectPage(RoutePanel.Page.Solo);
                Check(!Items(panel).Where(Displayed).OfType<TextBox>().Any() &&
                    Items(panel).Where(Displayed).OfType<CheckBox>().Any(c => c.IsEnabled));
            }
            Check((!guest || !Items(panel).OfType<TextBox>().Any()) &&
                Items(panel).Where(Displayed).OfType<Image>().Single().Source == image);
            Check(Items(panel).OfType<TextBlock>().Any(t => t.Text.Contains("100000001")));
            Check(Items(panel).OfType<Button>().All(b => b.IsTabStop) && Items(panel).OfType<CheckBox>().All(c => c.IsTabStop));
            Click("清空");
            Click(start);
            Check(received == null);
            if (guest)
            {
                Click("验证退出联机");
                Check(received?.Count == 1 && received["one"] is { ExitOnly: true, Solo: true, TestGuest: true, Routes.Length: 0 });
                received = null;
            }
            Click("全选路线");
            Click(start);
            Check(received?.Count == 1 && received["one"].Self == "100000001" && received["one"].Solo &&
                received["one"].TestGuest == guest && received["one"].Routes.Length == (guest ? 3 : 4));
            panel.SetRole(roles[1]);
            Click(start);
            Check(received != null && received.Single().Key == "two" && received["two"].Self == "100000002");
            if (!guest)
            {
                panel.SelectPage(RoutePanel.Page.Match);
                Check(!Items(panel).OfType<TextBlock>().Any(t => t.Text.Contains("100000001")));
                Check(!Items(panel).OfType<TextBox>().Any(t => t.Text == "甲队"));
                Click("手动上线");
                Check(received?.Count == 1 && received["two"] is { Solo: false, TeamName: "乙队" });
                panel.Match = (jobs, progress, _) =>
                {
                    progress(jobs.Keys.Single(), "联机测试错误");
                    var error = new System.Net.Http.HttpRequestException();
                    error.Data["SoulLink.GameAutomation.UserMessage"] = "联机测试错误";
                    throw error;
                };
                Click("手动上线");
                Check(Items(panel).Where(Displayed).OfType<TextBlock>().Count(t => t.Text == "联机测试错误") == 1 &&
                    !Items(panel).Where(Displayed).OfType<TextBlock>().Any(t => t.Text.Contains("任务中断")));
                panel.SelectPage(RoutePanel.Page.Solo);
            }
            panel.SetRole(null);
            Check(!Button(start).IsEnabled);
        }
        // Simulate the UI switching accounts while the first worker is still running.
        var panels = new[] { new RoutePanel(true), new RoutePanel(true) };
        var pending = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        var cancelled = new bool[2];
        static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        for (int i = 0; i < 2; ++i)
        {
            int index = i;
            var panel = panels[i];
            var role = roles[i];
            panel.SetRole(role);
            var choices = Items(panel).OfType<CheckBox>().ToArray();
            choices[0].IsChecked = i == 0;
            choices[2].IsChecked = i == 1;
            panel.Run = (jobs, progress, ct) =>
            {
                Check(jobs.Single().Key == role.Id && jobs.Single().Value.Routes.Single() == PotRoutes.GuestGroups[index * 2]);
                ct.Register(() => cancelled[index] = true);
                progress(role.Id, "测试进度" + index);
                return pending[index].Task;
            };
            Press(Items(panel).OfType<Button>().Single(b => Equals(b.Content, "开始占位调试")));
            Check(panel.Busy && panel.ActiveAccounts.Single() == role.Id);
        }
        Check(panels.All(panel => panel.Busy));
        Press(Items(panels[1]).OfType<Button>().Single(b => Equals(b.Content, "停止调试")));
        Check(cancelled[1] && !cancelled[0] && panels[0].Busy);
        Check(Items(panels[0]).OfType<TextBlock>().Any(t => t.Text == "测试进度0"));
        pending[1].SetCanceled();
        pending[0].SetResult();
        Check(panels.All(panel => !panel.Busy && panel.ActiveAccounts.Count == 0));
        Console.WriteLine("PASS two overlapping guest tests, independent 2P/4P choices, progress and stop");
        Console.WriteLine("shared roles, legacy UID ignored, solo isolation, routes, match queue, 4-member roster and tab stops passed");
    }

    private static async Task VerifySync()
    {
        using var stop = new CancellationTokenSource();
        Check(Meeting.ValidProgress("盗罐 · 使用原版 BGI 路线和通用导航") &&
              Meeting.ValidProgress("节点 3 · 重新定位并核对朝向 · 1/2") &&
              !Meeting.ValidProgress(null) && !Meeting.ValidProgress("bad\nstate") &&
              !Meeting.ValidProgress(new string('x', 257)));
        Check(Meeting.Budget("08/fight_14") == TimeSpan.FromSeconds(660) &&
              Meeting.Budget("07/loot_2") == TimeSpan.FromSeconds(360) &&
              Meeting.Budget("party") == TimeSpan.FromSeconds(360));
        Check(ExecutionDiagnostics.Phase("pot-face-retry") != null &&
              ExecutionDiagnostics.Phase("pot-move-retry") != null &&
              ExecutionDiagnostics.Phase("pot-replay") != null);
        var team = new Meeting(["A", "B", "C", "D"]);
        var ct = stop.Token;
        foreach (var point in new[] { "ready", "party", "07/tp_1", "07/fight_1", "07/fight_2", "07/end", "08/tp_1", "08/fight_1" })
        {
            var first = team.Arrive("A", point, ct);
            var second = team.Arrive("B", point, ct);
            var third = team.Arrive("C", point, ct);
            Check(!first.IsCompleted && !second.IsCompleted && !third.IsCompleted);
            await Task.WhenAll(first, second, third, team.Arrive("D", point, ct)).WaitAsync(TimeSpan.FromSeconds(1));
        }
        var waiting = team.Arrive("A", "08/end", ct);
        foreach (var (id, point) in new[] { ("A", "08/end"), ("B", "09/end"), ("D", "07/end"), ("X", "08/end") })
        {
            try { _ = team.Arrive(id, point, ct); throw new Exception("Bad quorum accepted"); }
            catch (InvalidDataException) { }
        }
        stop.Cancel();
        try { await waiting; throw new InvalidDataException(); } catch (OperationCanceledException) { }
        Check(PotRoutes.Valid(["07", "09", "10"]) && !PotRoutes.Valid(["99"]) && !PotRoutes.Valid(["07", "07"]));
        Console.WriteLine("four-member synchronization, cancellation, order, duplicates and outsider checks passed");
    }

    // Exercise the real binary and framing, with an invalid job rejected before any game lookup.
    private static async Task VerifyPipe(string worker, bool disconnect)
    {
        var name = "SoulLinkWorker-" + Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var child = Process.Start(new ProcessStartInfo(Path.GetFullPath(worker), $"--session-worker {name} {Environment.ProcessId}")
            { UseShellExecute = false, CreateNoWindow = true })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        await pipe.WaitForConnectionAsync(ct);
        if (disconnect)
        {
            // Simulate the host closing during startup, before any game job is sent.
            pipe.Dispose();
            await child.WaitForExitAsync(ct);
            Check(child.ExitCode != 0);
            Console.WriteLine("worker exited after host pipe closed");
            return;
        }
        await Wire.Write(pipe, new Job("", -1, "", "", "", [], "", [], null), ct);
        Check(await Wire.Read<Signal>(pipe, ct) is { Kind: "error", Value: "InvalidDataException" });
        await child.WaitForExitAsync(ct);
        Check(child.ExitCode == 1);
        Console.WriteLine("real worker pipe and invalid job rejection passed");
    }

    private static void VerifyPackage(string path)
    {
        using var bytes = new MemoryStream();
        using (var input = File.OpenRead(path)) input.CopyTo(bytes);
        static void Verify(Stream input)
        {
            input.Position = 0;
            using var zip = new ZipArchive(input, ZipArchiveMode.Read, true);
            Check(CommunityModulePackage.ValidWorkerArchive(zip));
            Check(!zip.Entries.Any(e => e.FullName.Contains("/占位/") ||
                e.FullName.StartsWith("worker/Assets/routes/", StringComparison.Ordinal) ||
                e.FullName.StartsWith("worker/Assets/Map/", StringComparison.Ordinal) ||
                e.FullName.EndsWith("/tp.json", StringComparison.Ordinal)));
            CommunityModulePackage.VerifyAuthor(zip, zip.GetEntry(CommunityModulePackage.AuthorProofEntry)!, "SoulLink");
        }
        Verify(bytes);
        bytes.Position = 0;
        using (var edit = new ZipArchive(bytes, ZipArchiveMode.Update, true))
        {
            var entry = edit.GetEntry("worker/OpenCvSharpExtern.dll")!;
            using var content = entry.Open();
            int first = content.ReadByte();
            content.Position = 0;
            content.WriteByte((byte)(first ^ 1));
        }
        try { Verify(bytes); throw new Exception("Tampered native binary accepted"); }
        catch (InvalidDataException) { }
        Console.WriteLine("worker archive, author signature and changed native file rejection passed");
    }
}
