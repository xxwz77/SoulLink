using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SoulLink.Relay;

namespace SoulLink.Services;

public sealed partial class RelayClient
{
    private bool _recordingV2;
    private long _recordingOrder;
    private sealed class ContinuousJob(string owner, long order)
    {
        internal readonly string Owner = owner;
        internal readonly long Order = order;
        internal int CleaningUp;
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, ContinuousJob> _continuousJobs = new();
    private bool RecordingShutdownPending => !_continuousJobs.IsEmpty;
    private Guid _recordingKey;
    internal bool SupportsRecordingJobs => _supportsRecordingJobs;
    internal bool SupportsContinuousRecording => _recordingV2 && _recordingKey != Guid.Empty;

    private Task<RelayResponse?> HandshakeAsync(long? login, string? sid)
        => SendAsync(new { Cmd = "ping", RecordingAccount = AccountId ?? "",
            RecordingLogon = login ?? 0, RecordingSid = sid ?? "" }, 5000);

    private void AcceptRecordingCapabilities(RelayResponse pong)
    {
        _supportsRecordingJobs = pong.RecordingJobs;
        _recordingV2 = pong.RecordingV2;
        _recordingKey = pong.RecordingKey;
    }

    // The queue checks this before writing. ReadyFor checks the peer, delivery mode,
    // Windows SID and login instance, including manually attached agents.
    private bool RecordingAllowed(string? id, Func<bool>? authorized)
        => QuickActionPlan.IsAuthorized(() =>
        {
            var config = App.Config;
            return !App.IsCoopClient && !string.IsNullOrWhiteSpace(id) && id == AccountId &&
                config.Settings.RecordAccountIds?.Contains(id) == true &&
                config.Accounts.Find(a => a.Id == id) is { } account &&
                AccountScope.IsAllowed(account, config) && AccountScope.UsesLocalDelivery(account) &&
                !AccountScope.IsPrimaryUser(account, config) && ReferenceEquals(ReadyFor(account, SessionId), this) &&
                (authorized?.Invoke() ?? true);
        });

    internal static string RecordingWindowError(int before, int after, int keep, bool jobs)
    {
        if (before is < 1 or > 600 || before > keep || after is < 0 or > 600)
            return "触发前时长须为 1 秒至当前缓存时长，触发后须为 0 至 600 秒。";
        // V1 pins pre-roll immediately. An older agent only sees the rolling history
        // when the host finishes waiting, so it must retain both sides together.
        return !jobs && before + after > keep
            ? "旧版代理的缓存无法覆盖完整的触发前后时长，请更新代理或缩短录像时长。" : "";
    }

    internal Task<RecordingSnapshot> StartContinuousAsync(Guid id, string owner, string userTag,
        string name, int beforeSeconds, int maxSeconds, CancellationToken ct, Func<bool> authorized)
        => ContinuousAsync("continuousStartV2", id, owner, userTag, name,
            beforeSeconds, maxSeconds, false, ct, authorized);

    internal Task<RecordingSnapshot> StopContinuousAsync(Guid id, string owner, int delaySeconds,
        bool waitForSave, CancellationToken ct, Func<bool> authorized)
        => ContinuousAsync("continuousStopV2", id, owner, "", "", 0, delaySeconds, waitForSave, ct, authorized);

    internal Task<RecordingSnapshot> RecordingStatusAsync(CancellationToken ct, Func<bool> authorized)
        => ContinuousAsync("continuousStatusV2", Guid.Empty, "", "", "", 0, 0, false, ct, authorized);

    private async Task<RecordingSnapshot> ContinuousAsync(string command, Guid id, string owner,
        string userTag, string name, int before, int seconds, bool waitForSave, CancellationToken ct,
        Func<bool> authorized)
    {
        if (!_recordingV2) return new() { Message = "当前代理不支持持续录制，请更新并重新连接代理。" };
        if (!SupportsContinuousRecording) return new() { Message = "无法核验录制账号与宿主身份，请重新连接代理。" };
        if (command != "continuousStatusV2" && (id == Guid.Empty || string.IsNullOrWhiteSpace(owner)))
            return new() { Message = "缺少持续录制任务编号或归属。" };
        if (command == "continuousStartV2" && (before < 0 ||
            before > Math.Clamp(App.Config.Settings.RecordKeepSeconds, 5, 600) || seconds is < 1 or > 86400))
            return new() { Message = "持续录制的回溯时长或最长时长超出范围。" };
        if (command == "continuousStopV2" && seconds is < 0 or > 600)
            return new() { Message = "延迟停止时长须为 0 至 600 秒。" };

        var lifetime = _cts;
        string? account = AccountId;
        var key = _recordingKey;
        if (_disposed || !IsConnected || lifetime == null) return new() { Message = "录制代理已断开。" };
        // 0 queued, 1 dispatched without a receipt, 2 completed or abandoned.
        int startPhase = 0;
        bool Allowed() => !ct.IsCancellationRequested && ReferenceEquals(_cts, lifetime) &&
            _recordingKey == key && authorized != null && RecordingAllowed(account, authorized);

        async Task<RecordingSnapshot> Request(object payload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            bool BeforeWrite()
            {
                if (!Allowed() || token.IsCancellationRequested) return false;
                if (command == "continuousStartV2")
                {
                    if (!_continuousJobs.TryAdd(id, new ContinuousJob(owner, Interlocked.Increment(ref _recordingOrder))))
                        return false;
                    if (Interlocked.CompareExchange(ref startPhase, 1, 0) != 0)
                    {
                        _continuousJobs.TryRemove(id, out _);
                        return false;
                    }
                }
                return true;
            }
            var response = await SendAsync(payload, 4000, token, BeforeWrite).ConfigureAwait(false);
            if (response is { Ok: false } && Interlocked.Exchange(ref startPhase, 2) == 1)
                _continuousJobs.TryRemove(id, out _);
            token.ThrowIfCancellationRequested();
            if (response?.AuthorizationDenied == true || !Allowed())
                return new() { Message = "录制授权或登录会话已变更。" };
            if (response == null) return new() { Message = "未收到录制回执，请核对录制状态。" };
            if (response.Recording is not { } result)
                return new() { Message = !response.Ok ? response.Message : "录制回执缺失。" };
            if (response.SessionId != SessionId || result.Ok != response.Ok ||
                response.RecordingId != result.RecordingId ||
                (id != Guid.Empty && (result.RecordingId != id || result.Owner != owner)) ||
                (result.Active && (result.RecordingId == Guid.Empty || string.IsNullOrWhiteSpace(result.Owner))))
                return new() { Message = "录制回执与目标会话或任务不符。" };
            Interlocked.Exchange(ref startPhase, 2);
            // The agent only accepts B after A is sealed. A's caller can still read its
            // receipt, but it no longer needs a client-side stop handle or retry.
            if (command == "continuousStartV2" && result.Ok && _continuousJobs.TryGetValue(id, out var current))
                foreach (var prior in _continuousJobs)
                    if (prior.Value.Order < current.Order) _continuousJobs.TryRemove(prior);
            if (!result.Active) _continuousJobs.TryRemove(result.RecordingId, out _);
            return result;
        }

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            // Bound each round trip, not the entire merge. A long recording can legitimately
            // take minutes to seal, while the agent still answers short status requests.
            deadline.CancelAfter(TimeSpan.FromSeconds(6));
            var reply = await Request(new { Cmd = command, RecordingKey = key, RecordingAccount = account,
                RecordingId = id, RecordingOwner = owner, Button = userTag, Hotkey = name,
                X = before, Delta = seconds }, deadline.Token).ConfigureAwait(false);
            if (!waitForSave) return reply;
            deadline.CancelAfter(Timeout.InfiniteTimeSpan);
            var status = new { Cmd = "continuousStatusV2", RecordingKey = key, RecordingAccount = account,
                RecordingId = id, RecordingOwner = owner };
            return await WaitForContinuousSaveAsync(reply, id, owner, token => Request(status, token),
                deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or ChannelClosedException or OperationCanceledException)
        {
            return new() { Message = ct.IsCancellationRequested
                ? "已取消等待，请核对实际录制状态。" : "录制通道已关闭或等待回执超时，请核对保存结果。" };
        }
        finally
        {
            // Cancellation may race a successful write. The caller has no handle yet, so
            // clean up the exact pending start before its authorization can be forgotten.
            if (Interlocked.Exchange(ref startPhase, 2) == 1 && ReferenceEquals(_cts, lifetime) && key == _recordingKey)
                await EndContinuousIfOwnedAsync(id, owner, CancellationToken.None).ConfigureAwait(false);
        }
    }

    internal static async Task<RecordingSnapshot> WaitForContinuousSaveAsync(RecordingSnapshot reply,
        Guid id, string owner, Func<CancellationToken, Task<RecordingSnapshot>> poll, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (id == Guid.Empty || string.IsNullOrWhiteSpace(owner) || reply.RecordingId != id || reply.Owner != owner)
                return !reply.Ok && reply.RecordingId == Guid.Empty ? new() { Message = reply.Message }
                    : new() { Message = "等待保存时录制任务已变更。" };
            if (!reply.Ok || reply.State == "completed") return reply;
            if (reply.State is not ("stopping" or "finalizing"))
                return reply with { Ok = false, Message = "代理未确认停止录制，请核对录制状态。" };
            // Never hold the serialized command pipe during the delay or the mux.
            await Task.Delay(reply.State == "stopping" ? 1000 : 500, ct).ConfigureAwait(false);
            reply = await poll(ct).ConfigureAwait(false);
        }
    }

    // Revocation may remove the account or flow itself. Only stop a job we dispatched
    // on this login, and never return a directory or recording details to the caller.
    internal Task EndContinuousIfOwnedAsync(Guid id, string owner, CancellationToken ct)
    {
        var lifetime = _cts;
        var key = _recordingKey;
        var account = AccountId;
        long login = DeliverySessionLogon;
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(owner) || !SupportsContinuousRecording ||
            lifetime == null || login <= 0 || !_continuousJobs.TryGetValue(id, out var job) ||
            job.Owner != owner || Interlocked.Exchange(ref job.CleaningUp, 1) != 0) return Task.CompletedTask;

        bool SameConnection() => ReferenceEquals(_cts, lifetime) && !lifetime.IsCancellationRequested &&
            key == _recordingKey && account == AccountId && login == DeliverySessionLogon &&
            _continuousJobs.TryGetValue(id, out var active) && ReferenceEquals(active, job) &&
            !_disposed && IsConnected && _pipe is { IsConnected: true } &&
            (WtsSessionQuery.ReadIdentity(SessionId)?.LogonTime is not long current || current == login);
        bool Allowed() => SameConnection() && IsDeliveryCommandAvailable() &&
            WtsSessionQuery.ReadIdentity(SessionId)?.LogonTime == login;
        var stop = new { Cmd = "continuousStopV2", RecordingKey = key, RecordingAccount = account,
            RecordingId = id, RecordingOwner = owner, Delta = 0 };
        void Finished() => _continuousJobs.TryRemove(new System.Collections.Generic.KeyValuePair<Guid, ContinuousJob>(id, job));

        // Cancelling the original action cancels the caller's wait, not the responsibility
        // to stop a recording whose start may already have reached the agent.
        var cleanup = RetryRecordingStopAsync(id, owner, SessionId, SameConnection,
            token => SendAsync(stop, 4000, token, Allowed), Finished);
        return ct.CanBeCanceled ? cleanup.WaitAsync(ct) : cleanup;
    }

    internal static async Task RetryRecordingStopAsync(Guid id, string owner, int sid,
        Func<bool> sameConnection, Func<CancellationToken, Task<RelayResponse?>> send, Action finished)
    {
        IDisposable? subscription = null;
        int running = 0;

        async Task<bool> AttemptAsync(bool initial)
        {
            using var limit = new CancellationTokenSource(5000);
            try
            {
                for (int attempt = 0; attempt < (initial ? 2 : 1); ++attempt)
                {
                    if (!sameConnection()) return true;
                    var reply = await send(limit.Token).ConfigureAwait(false);
                    if (reply == null) continue;
                    if (reply.SessionId != sid || reply.RecordingId != id) return false;
                    if (reply.RecordingNotOwned && !reply.Ok && reply.Recording == null) return true;
                    return reply.Recording is { State: "completed" or "failed" } result &&
                        result.RecordingId == id && result.Owner == owner;
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or ChannelClosedException or System.IO.IOException or
                OperationCanceledException or TimeoutException) { }
            return !sameConnection();
        }

        async Task RetryAsync()
        {
            try
            {
                if (!await AttemptAsync(false).ConfigureAwait(false)) return;
                Interlocked.Exchange(ref subscription, null)?.Dispose();
                finished();
            }
            finally { Volatile.Write(ref running, 0); }
        }

        // Enqueue promptly once, including a bounded retry if the input queue was full.
        // TickHub callbacks only start a request. A slow pipe cannot overlap retries.
        if (await AttemptAsync(true).ConfigureAwait(false)) { finished(); return; }
        subscription = TickHub.RegisterBackground("撤销授权后停止录像", 3, () =>
        {
            if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
            if (Volatile.Read(ref subscription) == null) Volatile.Write(ref running, 0);
            else _ = RetryAsync();
        });
    }
}
