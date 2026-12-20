using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Relay;

namespace SoulLink.Services;

/// <summary>控制台和流程共用同一投送门禁。这里只持有任务身份，不持有单帧或视频数据。</summary>
internal static class DesktopRecording
{
    internal const string ManualOwner = "toolbar";
    private static readonly ConcurrentDictionary<RelayClient, Capture> Active = new();
    private static readonly ConcurrentDictionary<RelayClient, byte> Starting = new();

    static DesktopRecording() => ConfigStore.ConfigurationChanged += _ =>
    {
        if (Active.IsEmpty) return;
        foreach (var job in Active.Values)
            if (!job.StillConfigured()) job.ScheduleCheck(revoked: true);
    };

    private static RecordingSnapshot Fail(string message) => new() { Message = message };
    private static int Session(Account account) => AccountStateCenter.Get(account.Id)?.SessionId ?? 0;
    private static int Keep(AppConfig cfg) => Math.Clamp(cfg.Settings.RecordKeepSeconds, 5, 600);

    // A toolbar request belongs to the connection proven by the displayed RDP tab.
    // Re-resolving only the account here could silently select a replacement login or agent.
    internal sealed record ConsoleBinding(Account Account, ModuleMessaging.RdpTarget Address,
        RdpClientBackend Backend, RdpSessionOperation.Session Login, RelayClient Relay)
    {
        internal bool Matches(Account account, int sessionId, RelayClient? current) =>
            ReferenceEquals(Account, account) && Address == ModuleMessaging.RdpTarget.From(account) &&
            Backend == account.RdpBackend && Login is { Protocol: 2, State: "Active", Id: > 0, LogonTime: > 0 } &&
            !string.IsNullOrWhiteSpace(Login.OwnerSid) && sessionId == Login.Id &&
            (Address.SessionId == 0 || Address.SessionId == sessionId) &&
            ReferenceEquals(Relay, current) && Relay.SessionId == sessionId && Relay.AccountId == Address.Id &&
            Relay.DeliverySessionLogon == Login.LogonTime && Relay.DeliveryOwnerSid == Login.OwnerSid &&
            !Relay.RetiringForEngineUpdate;
    }

    internal static Task<RecordingSnapshot> StatusAsync(Account account, CancellationToken ct, ConsoleBinding? console = null)
        => WithSessionAsync(account, console?.Login.Id ?? Session(account), App.Config, ct,
            (relay, allowed) => relay.SupportsContinuousRecording ? relay.RecordingStatusAsync(ct, allowed) :
                Task.FromResult(new RecordingSnapshot { State = "legacy", BufferEnabled = true,
                    KeepSeconds = Keep(App.Config), Message = "当前代理仅可保存回放，请更新并重新连接代理后使用持续录制。" }), console: console);

    internal static Task<RecordingSnapshot> SaveReplayAsync(Account account, CancellationToken ct, ConsoleBinding? console = null)
    {
        var cfg = App.Config;
        return WithSessionAsync(account, console?.Login.Id ?? Session(account), cfg, ct, (relay, allowed) =>
            SaveAsync(relay, allowed, account, cfg, "手动", Keep(cfg), 0, ct), console: console);
    }

    internal static Task<RecordingSnapshot> StartAsync(ConsoleBinding console, CancellationToken ct)
    {
        var cfg = App.Config;
        return WithSessionAsync(console.Account, console.Login.Id, cfg, ct, (relay, allowed) =>
            StartAsync(relay, console.Account, cfg, null, null, allowed, ct), console: console);
    }

    internal static Task<RecordingSnapshot> StopAsync(ConsoleBinding console, Guid id, CancellationToken ct)
        => WithSessionAsync(console.Account, console.Login.Id, App.Config, ct, (relay, allowed) =>
            StopAsync(relay, console.Account, null, id, 0, true, allowed, ct), console: console);

    internal static Task<RecordingSnapshot> SetBufferAsync(Account account, bool enabled, CancellationToken ct)
    {
        var cfg = App.Config;
        var s = cfg.Settings;
        var settings = (s.RecordFps, s.RecordQuality, s.RecordKeepSeconds);
        return WithSessionAsync(account, Session(account), cfg, ct, async (relay, allowed) =>
        {
            bool Current() => allowed() && (!enabled || settings ==
                (s.RecordFps, s.RecordQuality, s.RecordKeepSeconds));
            var reply = enabled
                ? await relay.RecordStartAsync(Math.Clamp(settings.RecordFps, 1, 30),
                    Math.Clamp(settings.RecordQuality, 10, 100), Keep(cfg), Current).ConfigureAwait(false)
                : await relay.RecordStopAsync(Current).ConfigureAwait(false);
            return new() { Ok = reply?.Ok == true, Message = reply?.Message ?? "未收到录屏设置回执。" };
        }, enabled: enabled);
    }

    // Resolve the actual connection and its login before leaving the caller. A switch to
    // another tile, a recycled session ID or a new agent can never retarget a queued click.
    private static Task<RecordingSnapshot> WithSessionAsync(Account account, int sessionId, AppConfig cfg,
        CancellationToken ct, Func<RelayClient, Func<bool>, Task<RecordingSnapshot>> action,
        Func<bool>? permission = null, bool enabled = true, ConsoleBinding? console = null)
    {
        if (!AccountScope.UsesLocalDelivery(account) || AccountScope.IsPrimaryUser(account, cfg) ||
            !AccountScope.IsAllowed(account, cfg) || App.IsCoopClient)
            return Task.FromResult(Fail("录像仅支持本机的 RDP 子会话。"));
        var id = account.Id;
        var user = account.UserName;
        if ((cfg.Settings.RecordAccountIds?.Contains(id) == true) != enabled)
            return Task.FromResult(Fail(enabled ? FlowNodeCatalog.RecordingSetup : "录屏选项已更改。"));
        bool ConsoleCurrent(RelayClient? current) => console == null ||
            (console.Login.Id == sessionId && console.Matches(account, Session(account), current));

        if (sessionId <= 0 || RelayClient.FindBySession(sessionId) is not { } relay ||
            !ConsoleCurrent(relay) || relay.DeliverySessionLogon <= 0 || relay.AccountId != id)
            return Task.FromResult(Fail("目标会话离线或代理通道未就绪。"));
        long login = relay.DeliverySessionLogon;

        bool Current() => !ct.IsCancellationRequested && !ScheduleRunnerHost.IsShuttingDown &&
            ReferenceEquals(App.Config, cfg) && cfg.Accounts.Contains(account) &&
            id == account.Id && user == account.UserName && AccountScope.IsAllowed(account, cfg) &&
            AccountScope.UsesLocalDelivery(account) && !AccountScope.IsPrimaryUser(account, cfg) &&
            (cfg.Settings.RecordAccountIds?.Contains(id) == true) == enabled &&
            relay.DeliverySessionLogon == login && relay.AccountId == id &&
            ReferenceEquals(relay, RelayClient.FindBySession(sessionId)) && ConsoleCurrent(relay) &&
            (permission == null || permission());

        return Task.Run(async () =>
        {
            try
            {
                if (!Current() || !ReferenceEquals(relay, RelayClient.ReadyFor(account, sessionId)) ||
                    FlowRunner.BindLocalSession(id, sessionId, cfg, Current, out _) is not { } owns)
                    return Fail("当前账号、登录会话或录屏授权已变更。");
                var result = await action(relay, owns).ConfigureAwait(false);
                return Current() ? result : Fail("录像目标或权限已变更。");
            }
            catch (OperationCanceledException) { return Fail("录像操作已取消。"); }
            catch (Exception ex) { return Fail("录像操作失败 · " + ex.Message); }
        });
    }

    internal static Task<RecordingSnapshot> ExecuteAsync(AutomationFlow flow, FlowNode node, Account target,
        int sessionId, AppConfig cfg, CancellationToken ct, Func<bool> allowed)
    {
        bool Selected() => allowed() && ReferenceEquals(FlowActionBinding.ResolveTarget(node, flow.AccountId, cfg, out _), target);
        return WithSessionAsync(target, sessionId, cfg, ct, async (relay, owns) =>
        {
            switch (node.Type)
            {
                case FlowNodeType.ActSaveRecording:
                    var (before, after) = FlowRunner.RecordingWindow(node, cfg);
                    var result = await SaveAsync(relay, owns, target, cfg, node.Get("trigger").Trim(),
                        before, after, ct).ConfigureAwait(false);
                    if (FlowNodeCatalog.LegacyReplay(node) && before != node.GetInt("seconds", 10))
                        result = result with { Message = result.Message + $"（已调整为前后各 {before} 秒）" };
                    return result;
                case FlowNodeType.ActStartRecording:
                    return await StartAsync(relay, target, cfg, flow, node, owns, ct).ConfigureAwait(false);
                case FlowNodeType.ActStopRecording:
                    return await StopAsync(relay, target, flow, Guid.Empty, node.GetInt("delaySeconds", 5),
                        node.GetBool("waitForSave", true), owns, ct).ConfigureAwait(false);
                default: return Fail("不支持的录像操作。");
            }
        }, Selected);
    }

    private static async Task<RecordingSnapshot> SaveAsync(RelayClient relay, Func<bool> allowed, Account target,
        AppConfig cfg, string label, int before, int after, CancellationToken ct)
    {
        var reply = await relay.SaveRecordingAsync(FlowRunner.UserTagOf(target.Id, cfg), label, before, after,
            ct, allowed).ConfigureAwait(false);
        return new() { Ok = reply?.Ok == true, Message = !string.IsNullOrWhiteSpace(reply?.Message)
            ? reply.Message : reply == null ? FlowRunner.RecordingReceipt(null) : reply.Ok ? "已保存回放" : "保存回放失败",
            Directory = reply?.Info ?? "" };
    }

    internal static int SafetySeconds(FlowNode? node)
    {
        int limit = Math.Clamp(node?.GetInt("maxMinutes", 120) ?? 120, 1, 1440) * 60;
        return node?.Get("stopMode") == "timed" ? Math.Clamp(node.GetInt("durationSeconds", 600), 1, limit) : limit;
    }

    private static async Task<RecordingSnapshot> StartAsync(RelayClient relay, Account account, AppConfig cfg,
        AutomationFlow? flow, FlowNode? node, Func<bool> allowed, CancellationToken ct)
    {
        // A very short recording can finish before its start receipt is processed. Publish
        // the handle before allowing another start on this pipe, even from another UI.
        if (!Starting.TryAdd(relay, 0)) return Fail("此会话正在开始录制，请稍后再试。");
        try { return await StartCoreAsync(relay, account, cfg, flow, node, allowed, ct).ConfigureAwait(false); }
        finally { Starting.TryRemove(relay, out _); }
    }

    private static async Task<RecordingSnapshot> StartCoreAsync(RelayClient relay, Account account, AppConfig cfg,
        AutomationFlow? flow, FlowNode? node, Func<bool> allowed, CancellationToken ct)
    {
        if (Active.TryGetValue(relay, out var existing) && existing.Matches(account, flow) &&
            ReferenceEquals(existing.Node, node))
        {
            var previous = await relay.RecordingStatusAsync(ct, allowed).ConfigureAwait(false);
            if (previous.Active && previous.RecordingId == existing.Id && previous.Owner == existing.Owner)
                return previous.State == "recording" ? previous with { Message = "该任务已在录制，未重复开始。" }
                    : Fail("上一段录像正在结束，请等待保存完成。");
        }
        var job = new Capture(relay, account, cfg, flow, node);
        string name = node?.Get("name").Trim() ?? "手动录制";
        var state = await relay.StartContinuousAsync(job.Id, job.Owner, FlowRunner.UserTagOf(account.Id, cfg),
            name.Length == 0 ? "自动录制" : name, node?.GetInt("beforeSeconds", 5) ?? 0,
            SafetySeconds(node), ct, allowed).ConfigureAwait(false);
        if (!state.Ok || state.RecordingId != job.Id || state.Owner != job.Owner || !state.Active)
            return state.Ok ? Fail("开始录制回执异常。") : state;
        if (!job.StillConfigured() || !QuickActionPlan.IsAuthorized(allowed))
        {
            await relay.EndContinuousIfOwnedAsync(job.Id, job.Owner, CancellationToken.None).ConfigureAwait(false);
            return Fail("开始录制时目标或授权发生变化，已请求停止。");
        }
        job.Watch();
        if (Active.TryGetValue(relay, out var old)) old.Remove();
        Active[relay] = job;
        if (!job.StillConfigured()) job.ScheduleCheck(revoked: true);
        return state;
    }

    private static Task<RecordingSnapshot> StopAsync(RelayClient relay, Account account, AutomationFlow? flow,
        Guid id, int delay, bool wait, Func<bool> allowed, CancellationToken ct)
    {
        if (!Active.TryGetValue(relay, out var job) || !job.Matches(account, flow) ||
            (flow == null && (id == Guid.Empty || id != job.Id)))
            return Task.FromResult(Fail(flow == null ? "当前没有由控制台发起的对应录像。"
                : "该账号没有由本流程开始的录像，未停止其他任务。"));
        return job.StopAsync(delay, wait, allowed, ct);
    }

    internal static async Task FinishPathAsync(AutomationFlow flow, HashSet<string>? path, bool failed)
    {
        if (Active.IsEmpty) return;
        foreach (var job in Active.Values)
        {
            if (!job.EndsWith(flow, path, failed)) continue;
            try
            {
                var result = await job.StopAsync(0, false, job.StillConfigured, ScheduleRunnerHost.ShutdownCts.Token)
                    .ConfigureAwait(false);
                if (!result.Ok) job.ScheduleCheck(revoked: true);
            }
            catch (Exception ex)
            {
                LogBus.Warn("录像收尾失败", ex.Message);
                job.ScheduleCheck(revoked: true);
            }
        }
    }

    // This handle belongs to one command pipe and one login. Replacing a handle never
    // lets a delayed stop or a late status response act on the next recording.
    private sealed class Capture(RelayClient relay, Account account, AppConfig cfg, AutomationFlow? flow, FlowNode? node)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly string Owner = flow == null ? ManualOwner : "flow:" + flow.Id;
        internal readonly FlowNode? Node = node;
        private readonly long _login = relay.DeliverySessionLogon;
        private readonly string _account = account.Id, _user = account.UserName;
        private readonly bool _onEnd = node?.Get("stopMode") == "flow";
        private readonly bool _onError = node?.GetBool("saveOnError", true) == true;
        private readonly bool _enabled = flow?.Enabled == true;
        private IDisposable? _monitor;
        private int _checking, _revoked;
        private volatile bool _stopRequested;

        internal bool Matches(Account target, AutomationFlow? source) =>
            ReferenceEquals(account, target) && ReferenceEquals(flow, source) && _login == relay.DeliverySessionLogon;
        internal bool EndsWith(AutomationFlow source, HashSet<string>? path, bool failed) =>
            !_stopRequested && ReferenceEquals(flow, source) && Node != null && (path == null || path.Contains(Node.Id)) &&
            (failed ? _onError : _onEnd);

        internal bool StillConfigured()
        {
            try
            {
                return Volatile.Read(ref _revoked) == 0 && ReferenceEquals(App.Config, cfg) &&
                    cfg.Accounts.Contains(account) && account.Id == _account && account.UserName == _user &&
                    AccountScope.IsAllowed(account, cfg) && AccountScope.UsesLocalDelivery(account) &&
                    !AccountScope.IsPrimaryUser(account, cfg) && cfg.Settings.RecordAccountIds?.Contains(_account) == true &&
                    relay.AccountId == _account && relay.DeliverySessionLogon == _login &&
                    ReferenceEquals(RelayClient.FindBySession(relay.SessionId), relay) &&
                    (flow == null || cfg.Automations.Contains(flow) && (!_enabled || flow.Enabled) && !flow.Paused &&
                        Node?.Type == FlowNodeType.ActStartRecording && flow.Nodes.Contains(Node) &&
                        ReferenceEquals(FlowActionBinding.ResolveTarget(Node, flow.AccountId, cfg, out _), account));
            }
            catch (InvalidOperationException) { return false; }
        }

        internal void Watch() =>
            _monitor = TickHub.RegisterBackground("持续录制完成回执", 5, () => ScheduleCheck(false));

        internal bool Remove()
        {
            bool removed = Active.TryRemove(new KeyValuePair<RelayClient, Capture>(relay, this));
            Interlocked.Exchange(ref _monitor, null)?.Dispose();
            return removed;
        }

        internal async Task<RecordingSnapshot> StopAsync(int delay, bool wait, Func<bool> allowed, CancellationToken ct)
        {
            var result = await relay.StopContinuousAsync(Id, Owner, delay, wait, ct,
                () => StillConfigured() && allowed()).ConfigureAwait(false);
            if (result.RecordingId == Id && result.Owner == Owner)
            {
                _stopRequested = result.Ok;
                if (!result.Active) Complete(result);
            }
            return result;
        }

        internal void ScheduleCheck(bool revoked)
        {
            if (revoked) Interlocked.Exchange(ref _revoked, 1);
            if (Interlocked.Exchange(ref _checking, 1) == 0) _ = Task.Run(CheckAsync);
        }

        private async Task CheckAsync()
        {
            try
            {
                if (!StillConfigured())
                {
                    await relay.EndContinuousIfOwnedAsync(Id, Owner, CancellationToken.None).ConfigureAwait(false);
                    Remove();
                    return;
                }
                var status = await relay.RecordingStatusAsync(ScheduleRunnerHost.ShutdownCts.Token, StillConfigured)
                    .ConfigureAwait(false);
                if (status.RecordingId == Id && status.Owner == Owner && !status.Active) Complete(status);
                else if (status.Ok && status.RecordingId != Id) Remove();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { LogBus.Warn("查询录像状态失败", ex.Message); }
            finally { Volatile.Write(ref _checking, 0); }
        }

        private void Complete(RecordingSnapshot state)
        {
            if (!Remove() || !StillConfigured()) return;
            string message = account.Caption + " · " + state.Message +
                (string.IsNullOrEmpty(state.Directory) ? "" : " · 保存目录 " + state.Directory);
            if (state.Ok) LogBus.Ok("持续录制完成", message);
            else LogBus.Warn("持续录制未完成", message);
        }
    }
}
