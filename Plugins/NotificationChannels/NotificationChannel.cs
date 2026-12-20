using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using SoulLink.Core;
using SoulLink.Services;

namespace SoulLink.Plugins.Notifications;

public sealed class NotificationChannel : IFlowNotificationChannel
{
    private sealed record FlowSend(byte[]? Screenshot, CancellationToken Request,
        TaskCompletionSource<DesktopPluginOperationResult> Finished);
    private sealed record Notice(string Account, string Title, string Body, DateTimeOffset Time, FlowSend? Flow = null);

    private sealed class Delivery(CancellationToken token)
    {
        internal readonly CancellationTokenSource Lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal readonly Channel<Notice> Queue = Channel.CreateBounded<Notice>(
            new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        internal Task Work = Task.CompletedTask;
    }

    private readonly object gate = new();
    private readonly List<Task> retired = [];
    private readonly HashSet<TaskCompletionSource> editing = [];
    private CancellationTokenSource? lifetime;
    private HttpClient? http;
    private string path = "";
    private Dictionary<string, string> values = [];
    private Delivery? delivery;
    private bool suspended;
    private string status = "";
    public string Id => ChannelProvider.Id;
    internal DeliveryLog Log { get; } = new(ChannelProvider.Id);
    public bool SupportsFlowScreenshot => ChannelProvider.MaxFlowScreenshotBytes > 0;
    internal string Status { get { lock (gate) return status; } }

    public void Start()
    {
        lock (gate)
        {
            if (lifetime != null) return;
            path = Path.Combine(AppIdentity.DataDir, "notification-channels", Id, ModuleMessaging.ProfileKey + ".json");
            var saved = File.Exists(path);
            values = ChannelProvider.Fields.ToDictionary(f => f.Key, f => f.Default);
            if (saved)
            {
                var encrypted = File.ReadAllText(path);
                if (!encrypted.StartsWith("dpapi:", StringComparison.Ordinal))
                    throw new InvalidDataException("通知配置无法解密。");
                var stored = JsonSerializer.Deserialize<Dictionary<string,string>>(SecretBox.Unprotect(encrypted))
                    ?? throw new InvalidDataException("通知配置无效。");
                foreach (var field in ChannelProvider.Fields)
                    if (stored.TryGetValue(field.Key, out var value)) values[field.Key] = value;
            }
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(ModuleMessaging.AccountLifetime);
            http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
                { Timeout = TimeSpan.FromSeconds(65), MaxResponseContentBufferSize = 1024 * 1024 };
            suspended = false;
            status = "";
            if (saved || ChannelProvider.Fields.Length == 0) StartDelivery();
            ModuleMessaging.Notification += OnNotice;
        }
    }

    private void StartDelivery()
    {
        var current = new Delivery(lifetime!.Token);
        delivery = current;
        var sending = Task.Run(() => SendLoopAsync(current));
#if CHANNEL_BIND
        var context = Context(values);
        current.Work = Task.WhenAll(sending, Task.Run(async () =>
        {
            try { await ChannelProvider.RunAsync(context, delta => UpdateBinding(current, delta), current.Lifetime.Token); }
            catch (OperationCanceledException) when (current.Lifetime.IsCancellationRequested) { }
            catch (Exception e) { Log.Write("receiver", "failed", e); Report(current, ErrorText(e)); }
        }));
#else
        current.Work = sending;
#endif
    }

    private ChannelContext Context(IReadOnlyDictionary<string,string> fields, string account = "",
        DateTimeOffset? time = null, FlowSend? flow = null)
        => new(fields, http!, time ?? DateTimeOffset.Now, account, flow?.Screenshot, flow != null);

    internal ChannelContext ContextForEditor(IReadOnlyDictionary<string,string> fields)
    {
        lock (gate) { EnsureActive(); return Context(fields); }
    }

    internal (CancellationTokenSource Lifetime, TaskCompletionSource Finished) BeginEditorOperation()
    {
        lock (gate)
        {
            EnsureActive();
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            editing.Add(finished);
            return (CancellationTokenSource.CreateLinkedTokenSource(lifetime!.Token), finished);
        }
    }

    internal void EndEditorOperation(TaskCompletionSource finished)
    {
        lock (gate)
        {
            editing.Remove(finished);
            finished.TrySetResult();
        }
    }

    internal Dictionary<string,string> Settings()
    {
        lock (gate) return new(values);
    }

    private void EnsureActive()
    {
        if (lifetime is not { IsCancellationRequested: false } || suspended)
            throw new InvalidOperationException("通知模块已停用。");
    }

    internal void Save(Dictionary<string,string> fields)
    {
        lock (gate)
        {
            EnsureActive();
            foreach (var field in ChannelProvider.Fields)
                if (field.Required && string.IsNullOrWhiteSpace(fields.GetValueOrDefault(field.Key)))
                    throw new InvalidOperationException("请填写" + field.Label + "。");
            Persist(fields);
            RetireDelivery();
            values = new(fields);
            StartDelivery();
            status = "配置已保存。";
        }
    }

    private void Persist(Dictionary<string,string> settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, SecretBox.Protect(JsonSerializer.Serialize(settings)));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

#if CHANNEL_BIND
    private void UpdateBinding(Delivery current, IReadOnlyDictionary<string,string> delta)
    {
        lock (gate)
        {
            if (current != delivery || current.Lifetime.IsCancellationRequested) return;
            var next = new Dictionary<string,string>(values);
            foreach (var (key, value) in delta) next[key] = value;
            Persist(next);
            values = next;
        }
    }
#endif

    private void OnNotice(string account, string title, string body)
    {
        lock (gate)
        {
            if (delivery == null || suspended || delivery.Lifetime.IsCancellationRequested) return;
            if (!delivery.Queue.Writer.TryWrite(new Notice(account, title, body, DateTimeOffset.Now)))
            {
                Log.Write("queue", "full");
                status = "通知等待队列已满，本条未发送。";
            }
        }
    }

    public Task<DesktopPluginOperationResult> SendFlowNotificationAsync(string accountId, string title, string body,
        byte[]? screenshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (lifetime is not { IsCancellationRequested: false } || suspended)
                return Reject("unavailable", "通知模块已停用或正在更新。");
            if (delivery == null || delivery.Lifetime.IsCancellationRequested)
                return Reject("unconfigured", "请先保存通知渠道的接收配置。");
            if (screenshot != null)
            {
                if (!SupportsFlowScreenshot) return Reject("unsupported-image", "此通知渠道不支持发送截图。");
                if (screenshot.Length == 0 || screenshot.Length > ChannelProvider.MaxFlowScreenshotBytes)
                    return Reject("image-size", $"截图为空或超过 {ChannelProvider.MaxFlowScreenshotBytes / (1024 * 1024)} MiB 的渠道限制。");
                if (!ChannelContext.IsJpeg(screenshot) && !ChannelContext.IsPng(screenshot))
                    return Reject("image-format", "截图须为 JPEG 或 PNG 图像。");
            }
            var flow = new FlowSend(screenshot, cancellationToken,
                new(TaskCreationOptions.RunContinuationsAsynchronously));
            if (!delivery.Queue.Writer.TryWrite(new Notice(accountId, title, body, DateTimeOffset.Now, flow)))
                return Reject("queue-full", "通知等待队列已满，本条未发送。");
            return flow.Finished.Task.WaitAsync(cancellationToken);
        }

        Task<DesktopPluginOperationResult> Reject(string reason, string message)
        {
            Log.Write("flow", reason);
            return Task.FromResult(new DesktopPluginOperationResult(false, message));
        }
    }

    private async Task SendLoopAsync(Delivery current)
    {
        var ct = current.Lifetime.Token;
        try
        {
            await foreach (var notice in current.Queue.Reader.ReadAllAsync(ct))
            {
                var flow = notice.Flow;
                string operation = flow == null ? "subscription" : "flow";
                ChannelContext context;
                lock (gate)
                {
                    if (delivery != current || ct.IsCancellationRequested)
                    {
                        Log.Write(operation, "cancelled");
                        flow?.Finished.TrySetResult(new(false, "通知模块已停用或接收配置已变更。"));
                        return;
                    }
                    if (flow != null && suspended)
                    {
                        Log.Write(operation, "suspended");
                        flow.Finished.TrySetResult(new(false, "通知模块正在更新。"));
                        continue;
                    }
                    context = Context(values, notice.Account, notice.Time, flow);
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, flow?.Request ?? default);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                int? session = flow == null ? null : AccountStateCenter.Get(notice.Account)?.SessionId;
                Log.Write(operation, "started", session: session);
                try
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    await ChannelProvider.SendAsync(context, notice.Title, notice.Body, timeout.Token);
                    Log.Write(operation, "submitted", session: session);
                    Report(current, $"最近发送成功 · {DateTime.Now:HH:mm:ss}");
                    flow?.Finished.TrySetResult(new(true, $"通知已通过 {ChannelProvider.Name} 提交。"));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Log.Write(operation, "cancelled", session: session);
                    flow?.Finished.TrySetResult(new(false, "通知模块已停用或接收配置已变更。"));
                    return;
                }
                catch (OperationCanceledException) when (flow?.Request.IsCancellationRequested == true)
                {
                    Log.Write(operation, "cancelled", session: session);
                    flow.Finished.TrySetCanceled(flow.Request);
                }
                catch (Exception e)
                {
                    Log.Write(operation, e is OperationCanceledException ? "timeout" : "failed", e, session);
                    string error = ErrorText(e);
                    Report(current, error);
                    flow?.Finished.TrySetResult(new(false, error));
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            int discarded = 0;
            while (current.Queue.Reader.TryRead(out var queued))
            {
                discarded++;
                queued.Flow?.Finished.TrySetResult(new(false, "通知模块已停用或接收配置已变更。"));
            }
            if (discarded > 0) Log.Write("queue", "cancelled", sent: 0, failed: discarded);
        }
    }

    internal static string ErrorText(Exception error) => error switch
    {
        InvalidOperationException e when e.GetType() == typeof(InvalidOperationException) => e.Message,
        HttpRequestException { StatusCode: { } code } => $"服务返回 HTTP {(int)code}。",
        OperationCanceledException => "操作已取消或超时。",
        _ => "操作失败，请核对渠道地址、凭据和网络。"
    };

    private void Report(Delivery current, string message)
    {
        lock (gate) if (current == delivery) status = message;
    }

    private void RetireDelivery()
    {
        if (delivery is not { } old) return;
        delivery = null;
        old.Queue.Writer.TryComplete();
        // Cancellation callbacks may involve a UI dispatcher. Run them outside this lock.
        var canceled = old.Lifetime.CancelAsync();
        retired.RemoveAll(t => t.IsCompletedSuccessfully);
        retired.Add(DisposeAsync());
        async Task DisposeAsync()
        {
            try { await Task.WhenAll(canceled, old.Work).ConfigureAwait(false); }
            finally { old.Lifetime.Dispose(); }
        }
    }

    public bool TrySuspendForUpdate() { lock (gate) { suspended = true; return true; } }
    public void ResumeAfterFailedUpdate() { lock (gate) suspended = false; }
    public async Task StopAsync()
    {
        Task[] tasks;
        CancellationTokenSource owner;
        HttpClient? client;
        lock (gate)
        {
            if (lifetime == null) return;
            ModuleMessaging.Notification -= OnNotice;
            owner = lifetime;
            lifetime = null;
            client = http;
            http = null;
            RetireDelivery();
            tasks = retired.Concat(editing.Select(item => item.Task)).ToArray();
            retired.Clear();
        }
        try { await owner.CancelAsync(); await Task.WhenAll(tasks); }
        finally { client?.Dispose(); owner.Dispose(); }
    }

    public FrameworkElement CreateLobbyView() => new ChannelView(this);
    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is ChannelView content) content.SetActive(active);
    }
}
