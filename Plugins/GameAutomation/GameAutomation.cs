using Advisor = System.Func<string, byte[]?, System.Threading.CancellationToken, System.Threading.Tasks.Task<string>>;
using PublicTask = System.Func<string, string, string, System.Action<string>, System.Func<bool>, System.Threading.CancellationToken, System.Threading.Tasks.Task>;
using RegisterAdvisor = System.Func<string, System.Func<string, byte[]?, System.Threading.CancellationToken, System.Threading.Tasks.Task<string>>, System.IDisposable>;
using SharedDispatch = System.Func<string, System.Func<bool>,
    System.Func<System.IO.Stream, int, string, System.Threading.CancellationToken, System.Threading.Tasks.Task>,
    System.Threading.CancellationToken, System.Threading.Tasks.Task>;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.GameAutomation;

public sealed partial class GameAutomation : IDesktopWorkerModule,
#if !LEGACY_EXECUTOR_HOST && !PRE_GROUP_EXECUTOR_HOST
    IDesktopSidebarGroup,
#endif
    IDesktopTaskModule, IDesktopModuleUpdateGuard, IServiceProvider
{
    public string Id => "game-automation";
    public IReadOnlyList<string> PageModuleIds { get; } = ["map-tracking", "coop-pots", "executor-maps", "gathering"];
    private FrameworkElement? description;
    public FrameworkElement CreateLobbyView() => description ??= new System.Windows.Controls.TextBlock
    {
        Text = "请在「模块仓库 → 轻量执行器」启用地图追踪、联机罐子、地图资源或 CD采集。联机狗粮仍在「联机大厅」中使用。",
        TextWrapping = TextWrapping.Wrap
    };
    public void SetLobbyViewActive(FrameworkElement view, bool active) { }
    public object? GetService(Type serviceType) =>
        serviceType == typeof(Func<string, bool>) ? (Func<string, bool>)(feature =>
#if !LEGACY_EXECUTOR_HOST
            feature is GuestDispatch.Script or GuestDispatch.RestartScript or PotRoutes.RoleImagesV1 or PotRoutes.SnapshotV2 ||
#endif
            feature is Job.EnsureWorld or Job.FileRouteCapability or Job.DebugScreenshots or Job.DebugScreenshotPaths or PotRoutes.ExitProbe or PotRoutes.LeaveHost or PotRoutes.RotationV2 or GuestDispatch.V2) :
        serviceType == typeof(PublicTask) ? (PublicTask)ExecuteFileAsync :
        serviceType == typeof(RunMatchedV1) ? (RunMatchedV1)ExecuteMatchedAsync :
        serviceType == typeof(RunRoutesV1) ? (RunRoutesV1)ExecuteRoutesAsync :
        serviceType == typeof(ObserveExecutionV1) ? (ObserveExecutionV1)ObserveActivity :
        serviceType == typeof(RegisterAdvisor) ? (RegisterAdvisor)Register : null;

    private Advisor? _advisor;
    private IDisposable Register(string version, Advisor advise)
    {
        if (version != "screen-advice-v1") throw new NotSupportedException();
        Interlocked.Exchange(ref _advisor, advise);
        return new Registration(this, advise);
    }

    private sealed class Registration(GameAutomation owner, Advisor callback) : IDisposable
    {
        public void Dispose() => Interlocked.CompareExchange(ref owner._advisor, null, callback);
    }

    private async Task<string> ConsultAsync(Stream pipe, string screen, CancellationToken token)
    {
        var advisor = Volatile.Read(ref _advisor);
        if (advisor == null) return "offline";
        byte[]? image = null;
        if (screen == "Unknown")
        {
            await Wire.Write(pipe, new Signal("go", "frame"), token).ConfigureAwait(false);
            image = new byte[1920 * 1080 * 3];
            await pipe.ReadExactlyAsync(image, token).ConfigureAwait(false);
        }
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(3000);
            var answer = await advisor(screen, image, limit.Token).ConfigureAwait(false);
            return answer is "back" or "manual" or "wait" ? answer : "offline";
        }
        catch (Exception) when (!token.IsCancellationRequested) { return "offline"; }
        finally { if (image != null) Array.Clear(image); }
    }

    private readonly SemaphoreSlim fileLaunch = new(1, 1);
    private sealed class LaunchSlot(SemaphoreSlim gate) : IDisposable
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0) gate.Release();
        }
    }

    private static Job ReadFileTask(string operation, string request)
    {
        if (operation != Job.FileRouteCapability) throw new NotSupportedException("当前执行器不支持此任务。");
        if (request.Length > Job.FileLimit * 2 ||
            JsonSerializer.Deserialize<Job>(request) is not { FileRoute: not null, GamePath: null, Fight: null,
                Coordinator: null, SaveScreenshots: false, Watch: false } job || !PotRoutes.ValidJob(job))
            throw new InvalidDataException("请核对本地路线和角色 UID。");
        return job;
    }

    private Task ExecuteFileAsync(string id, string operation, string request, Action<string> progress,
        Func<bool> authorized, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!authorized()) throw new UnauthorizedAccessException();
#if !LEGACY_EXECUTOR_HOST
        if (operation is "local-pots-v1" or "local-pots-images-v1")
        {
            var jobs = JsonSerializer.Deserialize<Dictionary<string,Job>>(request);
            if (jobs == null || !jobs.ContainsKey(id) || !PotRoutes.ValidGroup(jobs) ||
                (operation == "local-pots-images-v1") != jobs.Values.Any(j => j.PotRoleImages is { Count: > 0 }) ||
                jobs.Values.Any(j => j.TestGuest || j.ExitOnly || j.FileRoute != null ||
                    j.GamePath != null || j.MapData != null || j.RouteData != null))
                throw new InvalidDataException("请核对队伍、UID 和相同的路线顺序。");
            bool Allowed() => authorized() && jobs.Keys.All(key => AccountScope.Accounts().Any(a => a.Id == key));
            return ExecuteRoutesAsync(request, (key,message) => progress(message), Launch, Allowed, ct);
        }
#endif
        var job = ReadFileTask(operation, request);
        var profile = ModuleMessaging.ProfileKey;
        async Task<IDisposable> Launch(CancellationToken token)
        {
            await fileLaunch.WaitAsync(token).ConfigureAwait(false);
            return new LaunchSlot(fileLaunch);
        }
        var path = GameSettings.Read(profile).GetValueOrDefault(id)?.GamePath;
        return RunAsync(id, job with { GamePath = path }, null, progress,
            () => ModuleMessaging.ProfileKey == profile && authorized(), ct, Launch);
    }

    private Task ExecuteMatchedAsync(string id, string request, Action<string> progress,
        Func<CancellationToken, Task<IDisposable>> dispatch, Func<bool> authorized,
        Func<string, CancellationToken, Task> rendezvous, CancellationToken ct)
    {
        if (!authorized()) throw new UnauthorizedAccessException();
        var job = JsonSerializer.Deserialize<Job>(request);
        if (string.IsNullOrWhiteSpace(id) || job == null || job.Solo || !PotRoutes.ValidJob(job) ||
            job.Host != job.Members[0] || job.GamePath != null) throw new InvalidDataException();
        var profile = ModuleMessaging.ProfileKey;
        var path = GameSettings.Read(profile).GetValueOrDefault(id)?.GamePath;
        return RunAsync(id, job with { GamePath = path }, null, progress,
            () => ModuleMessaging.ProfileKey == profile && authorized(), ct, dispatch, rendezvous);
    }

    private Task ExecuteRoutesAsync(string request, Action<string, string> progress,
        Func<CancellationToken, Task<IDisposable>> dispatch, Func<bool> authorized, CancellationToken ct)
    {
        if (!authorized()) throw new UnauthorizedAccessException();
        var jobs = JsonSerializer.Deserialize<Dictionary<string, Job>>(request);
        if (jobs == null || !PotRoutes.ValidGroup(jobs)) throw new InvalidDataException();
        var profile = ModuleMessaging.ProfileKey;
        var settings = GameSettings.Read(profile);
        foreach (var id in jobs.Keys.ToArray())
            jobs[id] = jobs[id] with { GamePath = settings.GetValueOrDefault(id)?.GamePath };
        return RunTeamAsync(jobs, profile, progress, dispatch, authorized, ct);
    }
    private IDesktopSessionWorker worker = null!;
    private readonly object gate = new();
    private readonly Dictionary<string, TaskCompletionSource> active = new();
    private CancellationTokenSource shutdown = new();
    private bool suspended = true;

    public void BindWorker(IDesktopSessionWorker binding) => worker = binding;
    public void Start()
    {
        lock (gate)
        {
            if (shutdown.IsCancellationRequested) shutdown = new();
            suspended = false;
        }
    }
    public bool TrySuspendForUpdate()
    {
        lock (gate)
        {
            if (active.Count != 0) return false;
            suspended = true;
            return true;
        }
    }
    public void ResumeAfterFailedUpdate() => Start();
    public async Task StopAsync()
    {
        Task[] pending;
        lock (gate)
        {
            suspended = true;
            pending = active.Values.Select(v => v.Task).ToArray();
        }
        if (!shutdown.IsCancellationRequested) shutdown.Cancel();
        await Task.WhenAll(pending);
        activities.Clear();
        Interlocked.Exchange(ref _advisor, null);
        shutdown.Dispose();
    }

    public Task ExecuteAsync(string accountId, string operation, string request, Action<string> onEvent,
        Func<bool> authorized, CancellationToken ct)
    {
        if (!authorized()) throw new UnauthorizedAccessException();
        if (operation == Job.EnsureWorld && request == "")
            return RunAsync(accountId, Job.WorldProbe(), null, onEvent, authorized, ct);
        if (operation == PotRoutes.LeaveHost)
        {
            var leave = new Job("", 0, "", "", request, [], "", [], null, ExitOnly: true);
            if (!leave.IsGuestRelease) throw new InvalidDataException();
            return RunAsync(accountId, leave, null, onEvent, authorized, ct);
        }
        bool script = operation is GuestDispatch.Script or GuestDispatch.RestartScript;
        if (!script && operation is not (GuestDispatch.V1 or GuestDispatch.V2)) throw new UnauthorizedAccessException();
        var job = JsonSerializer.Deserialize<Job>(request);
        if (job is null || job.ModuleScript != null || job.RestartGuest || !GuestDispatch.Accepts(operation, job) ||
            (script ? job.MatchImage is not { Length: >= 33 and <= 131072 } : job.MatchImage != null))
            throw new InvalidDataException();
        var profile = ModuleMessaging.ProfileKey;
        var saved = GameSettings.Read(profile).GetValueOrDefault(accountId);
        return RunAsync(accountId, job with { Root = "", GamePath = saved?.GamePath }, null, onEvent, authorized, ct,
            readLegacyGamePath: operation == GuestDispatch.V1, moduleScript: script,
            restartProfile: operation == GuestDispatch.RestartScript ? profile : null);
    }

    private async Task RunAsync(string id, Job job, Meeting? meeting, Action<string> report, Func<bool> authorized, CancellationToken ct,
        Func<CancellationToken, Task<IDisposable>>? dispatch = null,
        Func<string, CancellationToken, Task>? rendezvous = null, bool readLegacyGamePath = false, bool moduleScript = false,
        byte[]? localPotSnapshot = null, string? restartProfile = null)
    {
        // Never execute code supplied by task JSON, profile data or editable route files.
        if (job.ModuleScript != null || job.RestartGuest || !moduleScript && job.MatchImage != null) throw new InvalidDataException();
#if LEGACY_EXECUTOR_HOST
        if (moduleScript) throw new NotSupportedException();
#endif
        var activity = CreateActivity(id, job);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IDisposable? turn = null;
        int authorizationLost = 0;
        bool accepted;
        lock (gate) accepted = !suspended && active.TryAdd(id, finished);
        if (!accepted)
        {
            activity.Fail("busy");
            throw new InvalidOperationException("执行器不可用或会话已有任务。");
        }
        try
        {
            activity.Stage("dispatch");
            using var life = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
            bool Current()
            {
                if (life.IsCancellationRequested) return false;
                if (authorized()) return true;
                Interlocked.Exchange(ref authorizationLost, 1);
                return false;
            }
            if (!Current()) throw new OperationCanceledException();
            async Task Communicate(Stream pipe, int central, string endpoint, CancellationToken token)
            {
                activity.Stage("worker");
                var resolved = job.IsGuestRelease ? null :
                    readLegacyGamePath ? GameSettings.ResolveGamePath(id, job.GamePath) : job.GamePath;
                if (!Current()) throw new OperationCanceledException();
                // The host invokes this callback only for the worker verified against the bound account.
                string? verifiedUser = App.Config.Accounts.SingleOrDefault(account => account.Id == id)?.UserName;
                using var stopRegistration = token.Register(() => Interlocked.Exchange(ref authorizationLost, 1));
                byte[]? script = null;
#if LEGACY_EXECUTOR_HOST
                ResourceCopy? maps = null;
                Dictionary<string,byte[]>? routes = null;
#else
                if (moduleScript)
                {
                    script = ModuleMessaging.ModuleData("coop-dogfood", GuestDispatch.Script, id);
                    if (script.Length is 0 or > GuestDispatch.MaxScriptBytes) throw new InvalidDataException();
                }
                var maps = job.IsGuestRelease || job.IsWorldProbe ? null :
                    JsonSerializer.Deserialize<ResourceCopy>(ModuleMessaging.ModuleData("executor-maps", "maps-v1", id))
                        ?? throw new InvalidDataException("请先导入地图资源。");
                Dictionary<string,byte[]>? routes = null;
                if (!job.IsGuestRelease && job.FileRoute == null && !job.ExitOnly)
                {
                    bool guest = job.TestGuest || job.Seat != 0;
                    var snapshot = localPotSnapshot ?? ModuleMessaging.ModuleData(guest ? "coop-dogfood" : "coop-pots",
                        guest ? "guest-routes-v1" : job.PotRoutesV2 ? PotRoutes.SnapshotV2 : "pot-routes-v1", id);
                    routes = JsonSerializer.Deserialize<Dictionary<string,byte[]>>(snapshot);
                    if (routes == null || routes.Count == 0 || routes.Values.Sum(v => (long)v.Length) > Job.FileLimit)
                        throw new InvalidDataException("请核对路线文件及大小。");
                    if (job.PotRoutesV2 && !PotRoutes.ReviewedSlRoutes(routes, job.Routes))
                        throw new InvalidDataException("匹配后 SL 路线已变化，请重新匹配。");
                }
#endif
                if (!Current()) throw new OperationCanceledException();
                var strategy = FightSource.ForRoute(job.FileRoute, () => !string.IsNullOrEmpty(verifiedUser)
                    ? BgiPathResolver.GetBoundPath(verifiedUser)
                    : throw new InvalidDataException("自动战斗需要已核验的会话。"), token);
                if (!Current()) throw new OperationCanceledException();
                await Wire.Write(pipe, job with
                {
                    GamePath = resolved, ModuleScript = script, Diagnostics = true, MapData = maps, RouteData = routes,
                    RestartGuest = restartProfile != null,
                    Fight = strategy,
                    Coordinator = central > 0 ? new CoordinatorTicket(central, endpoint) : null
                }, token).ConfigureAwait(false);
                activity.Dispatched(verifiedUser);
                bool mayRestart = restartProfile != null;
                while (true)
                {
                    var signal = await Wire.Read<Signal>(pipe, token).ConfigureAwait(false);
                    if (!Current()) throw new OperationCanceledException();
                    switch (signal.Kind)
                    {
                        case "screen-advice-v1" when signal.Value.Length <= 24 && signal.Value.All(char.IsAsciiLetter):
                            var action = await ConsultAsync(pipe, signal.Value, token).ConfigureAwait(false);
                            await Wire.Write(pipe, new Signal("go", action), token).ConfigureAwait(false);
                            break;
                        case "entry" when signal.Value.Length <= 40 && !signal.Value.Any(char.IsControl):
                            if (ExecutionDiagnostics.EntryPhase(signal.Value) is { } entryPhase) activity.Stage(entryPhase);
                            if (job.Seat == 0) report(signal.Value);
                            break;
                        case Job.DiagnosticSignal when signal.Value.Length <= 40:
                            activity.WorkerDiagnostic(signal.Value);
                            break;
                        case "meet" when signal.Value == GuestDispatch.RestartScript && mayRestart && restartProfile != null:
                            mayRestart = false;
                            if (GameSettings.Read(restartProfile).GetValueOrDefault(id)?.GamePath != resolved)
                                throw new OperationCanceledException();
                            // Ask the originating ride to recheck the user's preference before granting one close.
                            report(signal.Value);
                            if (!Current()) throw new OperationCanceledException();
                            await Wire.Write(pipe, new Signal("go", signal.Value), token).ConfigureAwait(false);
                            break;
                        case "meet" when signal.Value == "launch" && dispatch != null && turn == null:
                            report("等待本机错峰启动");
                            turn = await dispatch(token).ConfigureAwait(false);
                            if (!Current()) throw new OperationCanceledException();
                            await Wire.Write(pipe, new Signal("go", signal.Value), token).ConfigureAwait(false);
                            break;
                        case "meet" when signal.Value == "launched" && turn != null:
                            turn.Dispose();
                            turn = null;
                            report("原神已启动，请登录并进入世界");
                            await Wire.Write(pipe, new Signal("go", signal.Value), token).ConfigureAwait(false);
                            break;
                        case "meet" when rendezvous != null:
                            report(signal.Value);
                            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                            {
                                timeout.CancelAfter(Meeting.Budget(signal.Value));
                                try { await rendezvous(signal.Value, timeout.Token).ConfigureAwait(false); }
                                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
                                {
                                    activity.WorkerDiagnostic("failure:meeting-timeout");
                                    throw new TimeoutException("等待队员到达集合点超时。");
                                }
                            }
                            if (!Current()) throw new OperationCanceledException();
                            await Wire.Write(pipe, new Signal("go", signal.Value), token).ConfigureAwait(false);
                            break;
                        case "meet" when meeting != null:
                            report(signal.Value);
                            try { await meeting.Arrive(id, signal.Value, token).ConfigureAwait(false); }
                            catch (TimeoutException)
                            {
                                activity.WorkerDiagnostic("failure:meeting-timeout");
                                throw;
                            }
                            await Wire.Write(pipe, new Signal("go", signal.Value), token).ConfigureAwait(false);
                            break;
                        // Local co-op workers report preparation and corrections between barriers.
                        // Status is informational and can never advance or acknowledge a meeting.
                        case "state" when meeting == null || Meeting.ValidProgress(signal.Value):
                            if (job.Seat != 0 && ExecutionDiagnostics.StatePhase(signal.Value) is { } statePhase)
                                activity.Stage(statePhase);
                            report(signal.Value);
                            break;
                        case "done": return;
                        case "error":
                            if (signal.Value.Length > 80 || signal.Value.Any(char.IsControl)) throw new InvalidDataException();
                            if (signal.Value == "本会话已有游戏任务") activity.WorkerDiagnostic("failure:busy");
                            throw new WorkerFailure(signal.Value, job.IsWorldProbe ? activity.ErrorCode : null);
                        default: throw new InvalidDataException();
                    }
                }
            }
            // Only the host's pre-launch session check can be retried. Never replay a job
            // once a worker might have received it, even if the connection is lost.
            for (int attempt = 0; ; attempt++)
            {
                if (!Current()) throw new OperationCanceledException(life.Token);
                try
                {
                    if (!job.ExitOnly && (worker as IServiceProvider)?.GetService(typeof(SharedDispatch)) is SharedDispatch shared)
                        await shared(id, Current, Communicate, life.Token).ConfigureAwait(false);
                    else
                        await worker.RunAsync(id, Current, (pipe, token) => Communicate(pipe, 0, "", token), life.Token).ConfigureAwait(false);
                    break;
                }
                catch (InvalidOperationException error) when (!activity.Connected && attempt < 3 &&
                    error.Message == "目标账号的登录会话不可用。")
                {
                    activity.Stage("session-wait");
                    await Task.Delay(1000 * (attempt + 1), life.Token).ConfigureAwait(false);
                }
            }
            activity.Complete();
        }
        catch (Exception error)
        {
            string code = shutdown.IsCancellationRequested ? "stopped-module" :
                ct.IsCancellationRequested ? "stopped-request" :
                Volatile.Read(ref authorizationLost) != 0 ? "stopped-auth" : ExecutionDiagnostics.ErrorCode(error);
            if (!activity.Connected && code == "failed")
                code = error.Message switch
                {
                    "目标账号的登录会话不可用。" => "session-unavailable",
                    "工作进程已退出。" => "worker-exited",
                    "目标会话未确认工作进程启动。" => "worker-not-started",
                    _ => "launch-worker"
                };
            activity.Fail(code);
            throw;
        }
        finally
        {
            turn?.Dispose();
            lock (gate) { active.Remove(id); finished.TrySetResult(); }
        }
    }

    private sealed class WorkerFailure : Exception
    {
        internal WorkerFailure(string message, string? probeCode = null) : base(message)
        {
            if (probeCode != null && ExecutionDiagnostics.Reason(probeCode) != null)
                Data[ExecutionDiagnostics.ProbeFailureKey] = probeCode;
            var parts = message.Split(" · ");
            var node = Array.FindIndex(parts, p => p.StartsWith("节点 ", StringComparison.Ordinal));
            var technical = parts[^1].EndsWith("Exception", StringComparison.Ordinal);
            if (parts.Length >= 2 && !technical && node < 0)
            {
                Data["SoulLink.GameAutomation.UserMessage"] = $"{parts[0]} · {parts[^1]}";
                return;
            }
            Data["SoulLink.GameAutomation.UserMessage"] = node > 0 && node + 2 < parts.Length
                ? $"{parts[0]} · {parts[node]} · {(technical ? parts[node + 1] : parts[^1])}"
                : parts[0];
        }
    }

    private async Task RunTeamAsync(Dictionary<string, Job> jobs, string profile, Action<string, string> progress,
        Func<CancellationToken, Task<IDisposable>> dispatch, Func<bool> authorized, CancellationToken ct)
    {
        using var group = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
        bool solo = jobs.Values.Any(j => j.Solo);
        if (solo ? jobs.Count != 1 : jobs.Count is < 2 or > 4) throw new InvalidDataException();
        var meeting = solo ? null : new Meeting(jobs.Keys);
        byte[]? localPotSnapshot = null;
#if !LEGACY_EXECUTOR_HOST
        // Pin one snapshot for the whole local group, even across hot updates.
        if (jobs.Values.First() is { FileRoute: null, TestGuest: false, ExitOnly: false })
        {
            if (!authorized() || ModuleMessaging.ProfileKey != profile) throw new OperationCanceledException();
            var account = jobs.Keys.First();
            try { localPotSnapshot = ModuleMessaging.ModuleData("coop-pots", PotRoutes.SnapshotV2, account); }
            catch (NotSupportedException)
            {
                localPotSnapshot = ModuleMessaging.ModuleData("coop-pots", "pot-routes-v1", account);
                progress(account, "联机罐子模块尚未支持 SL 路线，使用旧版路线。");
            }
        }
#endif
        Exception? first = null;
        async Task Member(string id, Job job)
        {
            try
            {
                await RunAsync(id, job, meeting, point => progress(id, point),
                    () => ModuleMessaging.ProfileKey == profile && authorized(), group.Token, dispatch,
                    localPotSnapshot: localPotSnapshot).ConfigureAwait(false);
                if (!job.ExitOnly) progress(id, "完成");
            }
            catch (Exception error)
            {
                if (Interlocked.CompareExchange(ref first, error, null) == null)
                {
                    group.Cancel();
                    progress(id, ct.IsCancellationRequested ? "已停止" : error is WorkerFailure ? error.Message : error.GetType().Name);
                }
                else progress(id, "已停止");
            }
        }
        await Task.WhenAll(jobs.Select(pair => Member(pair.Key, pair.Value)));
        if (first != null) throw first;
    }
}
