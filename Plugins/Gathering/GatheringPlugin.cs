using System.IO;
using SoulLink.CoopSeat;
using System.Text.Json;
using System.Windows;
using SoulLink.Services;

namespace SoulLink.Plugins.Gathering;

public sealed class GatheringPlugin : IDesktopSidebarModule, IDesktopModuleUpdateGuard
{
    public string Id => "gathering";

    private readonly GatheringRuns runs = new();
    internal event Action? RunChanged;

    public void Start() => runs.Start();
    public bool TrySuspendForUpdate() => runs.TrySuspendForUpdate();
    public void ResumeAfterFailedUpdate() => Start();
    public async Task StopAsync()
    {
        try { await runs.StopAsync().ConfigureAwait(false); }
        finally { RunChanged = null; }
    }

    public FrameworkElement CreateLobbyView() => new GatheringView(this);

    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is GatheringView panel) panel.SetActive(active);
    }

    internal static GatheringStore Store(string profile, string accountId)
    {
        if (profile.Length != 64 || !profile.All(char.IsAsciiHexDigit)) throw new InvalidOperationException("请先登录 SoulLink。");
        if (profile != ModuleMessaging.ProfileKey) throw new UnauthorizedAccessException();
        var user = AccountScope.Accounts().Single(a => a.Id == accountId).UserName;
        var folder = ExecutorFiles.Folder(AppIdentity.DataDir, "CD采集", "配置文件");
        var routes = ExecutorFiles.Folder(AppIdentity.DataDir, "CD采集", "路线文件");
        var file = Path.Combine(folder, ExecutorFiles.Session(profile, accountId, user) + ".json");
        string Import(string source)
        {
            if (string.Equals(Path.GetDirectoryName(source), routes, StringComparison.OrdinalIgnoreCase))
            {
                ExecutorFiles.Local(source);
                return source;
            }
            var tag = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(source.ToUpperInvariant())))[..12];
            string title = Path.GetFileNameWithoutExtension(source);
            return ExecutorFiles.Route(routes, title[..Math.Min(title.Length, 100)] + "-" + tag + ".json",
                ExecutorFiles.Read(source, GatheringRoute.MaximumBytes));
        }
        if (!File.Exists(file))
        {
            var old = new GatheringStore(Path.Combine(AppIdentity.DataDir, "gathering", profile, "plans.json"));
            var seed = old.Read().Where(p => p.AccountId == accountId).Select(p =>
                File.Exists(p.RoutePath) ? p with { RoutePath = Import(p.RoutePath) } : p).ToArray();
            ExecutorFiles.Write(file, JsonSerializer.SerializeToUtf8Bytes(seed, ExecutorFiles.Json));
        }
        return new GatheringStore(file, accountId: accountId, import: Import);
    }

    internal async Task RunAsync(MessagingTarget target, Guid[] ids, Action<string> progress)
    {
        var profile = ModuleMessaging.ProfileKey;
        var accountLife = ModuleMessaging.AccountLifetime;
        string session = Session(target);
        if (session.Length == 0 || !target.Online || !TargetStillAvailable(target))
            throw new InvalidOperationException("请刷新并选择已登录的目标 Windows 会话。");
        var pending = runs.RunAsync(session, profile, accountLife, ct => ExecuteAsync(target, ids, profile, progress, ct));
        RunChanged?.Invoke();
        try { await pending.ConfigureAwait(false); }
        finally { RunChanged?.Invoke(); }
    }

    internal (bool Busy, bool CanStop) RunState(MessagingTarget target, string profile, CancellationToken accountLife) =>
        runs.State(Session(target), profile, accountLife);
    internal Task CancelAsync(MessagingTarget target) =>
        runs.CancelAsync(Session(target), ModuleMessaging.ProfileKey, ModuleMessaging.AccountLifetime);
    internal static string Session(MessagingTarget target) => SessionService.BareName(target.User).Trim();

    private static bool TargetStillAvailable(MessagingTarget selected) => ModuleMessaging.Targets().Any(target =>
        target.Id == selected.Id && target.RdpTargetStamp == selected.RdpTargetStamp && target.Online);

    private static async Task ExecuteAsync(MessagingTarget selected, Guid[] ids, string profile, Action<string> progress,
        CancellationToken ct)
    {
        bool Authorized()
        {
            if (ct.IsCancellationRequested) return false;
            try { return ModuleMessaging.ProfileKey == profile; }
            catch (InvalidOperationException) { return false; }
        }

        string? logSession = AccountStateCenter.Get(selected.Id)?.SessionId is > 0 and var number ? $"session-{number}" : null;
        int completed = 0, skipped = 0;
        void Report(string result, Exception? error = null) => ApplicationLog.Write("app",
            $"feature=gathering operation=run result={result} tasks={ids.Length} completed={completed} skipped={skipped}" +
            (error == null ? "" : $" error={error.GetType().Name}"), logSession);
        try
        {
            Report("started");
            var runner = new GatheringRunner(Store(profile, selected.Id), DispatchAsync, TimeProvider.System);
            for (int i = 0; i < ids.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                string prefix = $"{i + 1}/{ids.Length} · ";
                var result = await runner.RunAsync(ids[i], selected.Id, message => progress(prefix + message), Authorized, ct);
                if (result is GatheringRunResult.Completed or GatheringRunResult.CompletedEdited) completed++;
                else skipped++;
                progress(prefix + (result switch
                {
                    GatheringRunResult.Completed => "路线执行完成，已开始冷却。",
                    GatheringRunResult.CompletedEdited => "路线执行完成，任务的目标已修改或删除。",
                    GatheringRunResult.NotDue => "尚在冷却，已跳过。",
                    _ => "任务已删除或改用其他会话，已跳过。",
                }));
            }
            Report(completed > 0 ? "completed" : "skipped");
        }
        catch (OperationCanceledException) { Report("cancelled"); progress("采集任务已停止。"); }
        catch (Exception error)
        {
            Report("failed", error);
            string message = error.Data["SoulLink.GameAutomation.UserMessage"] as string ?? error switch
            {
                InvalidDataException or InvalidOperationException => error.Message,
                NotSupportedException => "请在「模块仓库」启用支持单机文件路线的轻量化 BGI 执行器。",
                IOException when error.InnerException != null => error.Message,
                IOException or UnauthorizedAccessException => "无法读取路线、保存配置或连接目标会话。",
                JsonException => "路线或任务设置不是有效的 JSON。",
                _ => "执行器未确认完成。请查看应用日志。",
            };
            progress(message);
        }

        Task DispatchAsync(string account, string operation, string request, Action<string> report, Func<bool> authorized, CancellationToken token)
        {
            if (!authorized() || !TargetStillAvailable(selected)) throw new OperationCanceledException(token);
            return ModuleMessaging.RunModuleTaskAsync("game-automation", account, operation, request, report, authorized, token);
        }
    }
}
