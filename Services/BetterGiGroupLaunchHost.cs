using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

#if COOP_DOGFOOD_MODULE
// Share the exact session, installation and configuration guards with the installed
// launcher. The module needs the authenticated process receipt before the gate opens.
internal sealed class TrackedGroupLaunch(Func<int, string, DateTimeOffset, FlowBgiRunReceipt, bool> record,
    Func<int, string, Func<bool>, CancellationToken, Task>? prepareWorld = null,
    Func<int, string, string, Func<bool>, CancellationToken, Task<bool>>? stopFailedAttempt = null)
{
#else
internal interface IBetterGiGroupLaunchHost
{
    Task<BetterGiGroupLaunchResult> LaunchAsync(string accountId, string groupName, string requiredScriptFolder,
        Func<byte[], byte[]?> updateFields, Func<CancellationToken, Task<IDisposable>> waitForStart,
        Action<string, int> onProgress, Func<bool> authorized, CancellationToken ct);
    Task<BetterGiGroupLaunchResult> LaunchAsync(string accountId, string groupName, string requiredScriptFolder,
        Func<byte[], byte[]?> updateFields, Func<CancellationToken, Task<IDisposable>> waitForStart,
        Action<string, int> onProgress, Func<bool> authorized, CancellationToken ct, bool closeGameBeforeLaunch);
}

internal sealed record BetterGiGroupLaunchResult(bool Started, int? SessionId, string Phase, string? Reason,
    long TotalMs, long? StopMs, long? WriteMs, long? DispatchWaitMs, long? LaunchMs, string? Error = null, int? HResult = null);

internal sealed class BetterGiGroupLaunchHost : IBetterGiGroupLaunchHost
{
    internal static IBetterGiGroupLaunchHost Instance { get; } = new BetterGiGroupLaunchHost();

    public Task<BetterGiGroupLaunchResult> LaunchAsync(string accountId, string groupName, string requiredScriptFolder,
        Func<byte[], byte[]?> updateFields, Func<CancellationToken, Task<IDisposable>> waitForStart,
        Action<string, int> onProgress, Func<bool> authorized, CancellationToken ct) =>
        LaunchAsync(accountId, groupName, requiredScriptFolder, updateFields, waitForStart, onProgress, authorized, ct, false);
#endif

    public async Task<BetterGiGroupLaunchResult> LaunchAsync(string accountId, string groupName, string requiredScriptFolder,
        Func<byte[], byte[]?> updateFields, Func<CancellationToken, Task<IDisposable>> waitForStart,
        Action<string, int> onProgress, Func<bool> authorized, CancellationToken ct, bool closeGameBeforeLaunch)
    {
        int? sessionId = null;
        string phase = "binding";

        var elapsed = Stopwatch.StartNew();
        long? stopMs = null, writeMs = null, dispatchWaitMs = null, launchMs = null;
        BetterGiGroupLaunchResult Result(bool ok, string? reason = null, Exception? error = null) =>
            new(ok, sessionId, phase, reason, elapsed.ElapsedMilliseconds, stopMs, writeMs, dispatchWaitMs, launchMs,
                error?.GetType().Name, error?.HResult);
        BetterGiGroupLaunchResult Fail(string reason, Exception? error = null) => Result(false, reason, error);

        try
        {
            var cfg = App.Config;
            var account = cfg.Accounts.SingleOrDefault(a => a.Id == accountId);
            if (account == null || !AccountScope.UsesLocalDelivery(account) || !AccountScope.IsAllowed(account, cfg) || !authorized())
                return Fail("会话绑定或启动授权已失效。");
            if (!CoopRideLaunch.ValidGroupName(groupName) || !CoopRideLaunch.ValidGroupName(requiredScriptFolder))
                return Fail("配置组或脚本目录名无效。");

            phase = "bgi_path";
            var primary = !App.IsCoopClient && AccountScope.IsPrimaryUser(account, cfg)
                ? QuickActionPlan.ResolveCurrentPrimarySession() : null;
            string ReadPath() => primary == null ? BgiPathResolver.GetTaskPath(account.UserName) : BgiPathResolver.GetBoundPath(account.UserName);
            string exe = ReadPath();
            if (!SoulLink.Relay.BgiSessionLaunch.TryExecutable(exe, out var fullExe) || !File.Exists(fullExe))
                return Fail("未找到该会话配置的 BetterGI.exe。");

            phase = "session";
            var sessions = await SessionService.QueryAsync().ConfigureAwait(false);
            var session = primary == null ? SessionService.Find(sessions, account.UserName)
                : sessions.FirstOrDefault(candidate => candidate.Id == primary.Id);
            if (session == null) return Fail("未找到目标 Windows 登录会话。");
            if (App.IsCoopClient && session.Id != SessionService.CurrentSessionId)
                return Fail("联机狗粮独立客户端只启动当前 Windows 会话的 BetterGI。");
            sessionId = session.Id;

            var gate = CoopRideLaunch.InstallationGate(fullExe);
            await gate.WaitAsync(ct);
            try
            {
                bool Current() => !ct.IsCancellationRequested && authorized() && cfg == App.Config &&
                    AccountScope.IsAllowed(account, cfg) && string.Equals(exe, ReadPath(), StringComparison.OrdinalIgnoreCase) &&
                    (primary == null || QuickActionPlan.IsPhysicalConsoleSession(session.Id));
                var owns = FlowRunner.BindLocalSession(accountId, session.Id, cfg, Current, out string sid);
                if (owns == null || !owns()) return Fail("无法核实目标会话的 Windows 用户或当前控制权。");

#if !COOP_STANDALONE_CLIENT
                Task<bool> CheckAgentAsync() =>
#if COOP_DOGFOOD_MODULE
                    SoulLink.Plugins.CoopDogfood.CoopAgentPreflight.ReadyAsync(accountId, session.Id, owns, ct);
#else
                    ModuleMessaging.EnsureSessionAgentAsync(accountId, session.Id, owns, ct);
#endif
                phase = "agent_preflight";
                onProgress("agent_preflight", session.Id);
                if (!await CheckAgentAsync().ConfigureAwait(false) || !owns())
                    return Fail("未能确认本地会话代理或发车授权，未启动 BetterGI。");
#endif
                phase = "configuration_group";
                string root = Path.GetDirectoryName(fullExe)!;
                if (CoopRideLaunch.GroupFile(root, groupName) is not { } file)
                    return Fail("配置组名称无效。");
                if (!File.Exists(file)) return Fail("BetterGI 中找不到绑定的配置组。");
                if (!CoopRideLaunch.ValidPath(root, file)) return Fail("配置组路径无法安全核验。");

                phase = "shared_installation";
                string? DirectoryConflict(bool refresh = false) =>
                    BgiPathResolver.FindTaskDirectoryConflict(cfg, accountId, fullExe,
                        writableData: true, refresh: refresh, sessionId: session.Id);
                if (DirectoryConflict(refresh: true) is { } conflict) return Fail(conflict);

                // Validate the configuration before interrupting the current task.
                phase = "configuration_content";
                if (updateFields(File.ReadAllBytes(file)) == null) return Fail("配置组字段校验未通过。");

                phase = "script_path";
                string scriptPath = Path.Combine(root, "User", "JsScript", requiredScriptFolder, "main.js");
                if (!File.Exists(scriptPath) || !CoopRideLaunch.ValidPath(root, scriptPath))
                    return Fail("BetterGI 未找到所需脚本的 main.js。");

                phase = "stop_previous";
                long began = elapsed.ElapsedMilliseconds;
#if COOP_DOGFOOD_MODULE
                var stopped = stopFailedAttempt != null
                    ? new BgiTaskPreparer.Result { Ok = await stopFailedAttempt(session.Id, sid, fullExe, owns, ct).ConfigureAwait(false) }
                    : await BgiStartGuard.BeforeStartAsync(session.Id, fullExe, ct, authorize: owns);
#else
                var stopped = await BgiStartGuard.BeforeStartAsync(session.Id, fullExe, ct, authorize: owns);
#endif
                stopMs = elapsed.ElapsedMilliseconds - began;
                string? blocked = null;
                bool CanWrite()
                {
                    blocked = !owns() ? "车次授权或会话归属已变化。"
                        : !CoopRideLaunch.ValidPath(root, file) ? "配置组路径无法安全核验。"
#if !COOP_DOGFOOD_MODULE
                        : DirectoryConflict() is { } changed ? changed
#endif
                        : BgiTaskPreparer.HasRunningProcess(session.Id, fullExe) ? "检测到 BetterGI 正在运行，已停止写入配置组。"
                        : null;
                    return blocked == null;
                }
#if !COOP_DOGFOOD_MODULE
                if (stopped.Ok && DirectoryConflict(refresh: true) is { } afterStop) return Fail(afterStop);
#endif
                if (!stopped.Ok || !CanWrite()) return Fail("未确认原 BetterGI 退出，或准备期间的会话授权已变化。");

#if COOP_DOGFOOD_MODULE
                if (prepareWorld != null)
                {
                    phase = "world_preflight";
                    bool Exclusive() => owns() && !BgiTaskPreparer.HasRunningProcess(session.Id);
                    if (!Exclusive()) return Fail("会话已有其他 BetterGI 任务。");
                    await prepareWorld(session.Id, sid, Exclusive, ct).ConfigureAwait(false);
                    if (!Exclusive()) return Fail("预检期间会话或控制权发生变化。");
                }
#endif
                phase = "configuration_write";
                began = elapsed.ElapsedMilliseconds;
                var (status, updated) = await BgiGroupWrite.PrepareAsync(file, updateFields, CanWrite, ct).ConfigureAwait(false);
                writeMs = elapsed.ElapsedMilliseconds - began;
                if (status != BgiGroupWrite.Result.Verified)
                {
                    phase = $"configuration_write_{status}";
                    return Fail(status switch
                    {
                        BgiGroupWrite.Result.GuardLost => blocked ?? "发车条件已变化。",
                        BgiGroupWrite.Result.InvalidGroup => "原 BetterGI 退出后，配置组复查未通过。",
                        BgiGroupWrite.Result.Busy => "配置组文件持续被占用，请检查是否有其他程序正在编辑。",
                        BgiGroupWrite.Result.ChangedBeforeWrite => "写入前配置组持续变化，已停止发车。",
                        _ => "配置组写入后又被修改，已停止发车。"
                    });
                }
                onProgress("configuration_ready", session.Id);

                phase = "dispatch_wait";
                began = elapsed.ElapsedMilliseconds;
                onProgress("dispatch_wait", session.Id);
                using var start = await waitForStart(ct).ConfigureAwait(false);
                dispatchWaitMs = elapsed.ElapsedMilliseconds - began;
                if (!CanWrite() || !File.Exists(scriptPath) || !CoopRideLaunch.ValidPath(root, scriptPath) ||
                    !File.ReadAllBytes(file).AsSpan().SequenceEqual(updated))
                    return Fail("等待启动期间，配置组、脚本或会话已变化。");

#if COOP_DOGFOOD_MODULE
                if (prepareWorld != null && BgiTaskPreparer.HasRunningProcess(session.Id))
                    return Fail("等待期间已有其他 BetterGI 任务，已取消发车。");
#endif
                if (closeGameBeforeLaunch)
                {
                    phase = "close_game";
                    onProgress("close_game_requested", session.Id);
                    if (!await BgiTaskPreparer.CloseSessionGameAsync(session.Id, CanWrite, ct).ConfigureAwait(false))
                        return Fail("未确认当前会话的原神已退出，未启动 BetterGI。");
                    onProgress("close_game_confirmed", session.Id);
                    if (!CanWrite() || !File.ReadAllBytes(file).AsSpan().SequenceEqual(updated))
                        return Fail("关闭原神期间，配置组或会话已变化。");
                }

#if !COOP_STANDALONE_CLIENT
                phase = "agent_recheck";
                if (!await CheckAgentAsync().ConfigureAwait(false) || !CanWrite() ||
                    !File.ReadAllBytes(file).AsSpan().SequenceEqual(updated))
                    return Fail("发车前会话代理、授权或配置组复核未通过，未启动 BetterGI。");
#endif
                phase = "launch_receipt";
                began = elapsed.ElapsedMilliseconds;
#if COOP_DOGFOOD_MODULE
                var baseline = BgiDataCenter.ReadTaskLogBaseline(fullExe, DateTime.Now);
                if (!CanWrite()) return Fail("发车前会话或配置已变化。");
                var requestedAt = DateTimeOffset.UtcNow;
#endif
                onProgress("launch_requested", session.Id);
                string arguments = "--startGroups " + BgiTaskArguments.QuoteName(groupName);
#if COOP_DOGFOOD_MODULE
                var launched = App.IsCoopClient
                    ? await SystemLauncher.LaunchRoleBgiAsync(session.Id, sid, fullExe, arguments, root, false, 0, owns, ct)
                        .ConfigureAwait(false)
                    : await SystemLauncher.LaunchQuickActionAsync(session.Id, sid, false, fullExe, arguments, root, ct, owns)
                        .ConfigureAwait(false);
#elif COOP_STANDALONE_CLIENT
                var launched = await Task.Run(() =>
                    SystemLauncher.LaunchCurrentSessionBgi(session.Id, sid, fullExe, arguments, root, owns, ct), ct);
#else
                var launched = await ActionService.LaunchFlowProgramAsync(accountId, session.Id, sid, fullExe,
                    arguments, root, ct, owns, false, ProgramLaunchMode.ChildProcess);
#endif
                launchMs = elapsed.ElapsedMilliseconds - began;
#if COOP_DOGFOOD_MODULE
                if (launched.Pid > 0)
                {
                    phase = "process_receipt";
                    if (CoopHostLaunchReceipt.Verify(launched, session.Id, sid, fullExe, requestedAt, owns) is not { } started)
                        return Fail("无法核实本次启动的 BetterGI 进程，未登记后续任务。");
                    if (!record(session.Id, sid, requestedAt, new(fullExe, groupName, false, launched.Pid, started,
                        baseline.Day, baseline.Offset, baseline.Identity, baseline.Fingerprint)))
                        return Fail("BetterGI 已启动，但未能核实本车配置组归属，未登记后续任务。");
                    phase = launched.Ok && launched.BgiForegroundConfirmed == true ? "launch_receipt" : "foreground_unconfirmed";
                    return Result(true);
                }
                if (launched.Ok) return Fail("未收到本次 BetterGI 进程标识，未登记后续任务。");
#endif
                if (!launched.Ok)
                    return Fail(launched.Message switch
                    {
                        "BetterGI 可能已启动，但未确认窗口取得前台。请查看目标会话。" => "BetterGI 可能已启动，但未确认窗口取得前台。",
                        "角色代理无法准备 BetterGI，请检查代理版本和投送状态。" => "角色代理无法准备 BetterGI，请检查代理版本和投送状态。",
                        "角色会话代理未在线。" => "角色会话代理未在线。",
                        "角色账号或登录会话已变化。" => "角色账号或登录会话已变化。",
                        "未收到角色代理的 BetterGI 前台确认，请查看目标会话。" => "未收到角色代理的 BetterGI 前台确认。",
                        _ => "启动请求未收到成功回执，请核对该会话同时间段的代理日志。"
                    });
                return Result(true);
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or System.ComponentModel.Win32Exception or HttpRequestException
#if COOP_DOGFOOD_MODULE
            or ArgumentException
#endif
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return Fail($"配置组启动在 {phase} 阶段出现 {ex.GetType().Name}（0x{ex.HResult:X8}）。", ex);
        }
    }

}
