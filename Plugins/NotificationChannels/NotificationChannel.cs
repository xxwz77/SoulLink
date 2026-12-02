using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using SoulLink.Core;
using SoulLink.Services;

namespace SoulLink.Plugins.Notifications;

public sealed class NotificationChannel : ISoulLinkDesktopPlugin
{
    private sealed record Notice(string Account, string Title, string Body, DateTimeOffset Time);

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
            catch (Exception e) { Report(current, ErrorText(e)); }
        }));
#else
        current.Work = sending;
#endif
    }

    private ChannelContext Context(IReadOnlyDictionary<string,string> fields, string account = "", DateTimeOffset? time = null)
        => new(fields, http!, time ?? DateTimeOffset.Now, account);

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
                status = "通知等待队列已满，本条未发送。";
        }
    }

    private async Task SendLoopAsync(Delivery current)
    {
        var ct = current.Lifetime.Token;
        try
        {
            await foreach (var notice in current.Queue.Reader.ReadAllAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                ChannelContext context;
                lock (gate)
                {
                    if (delivery != current) return;
                    context = Context(values, notice.Account, notice.Time);
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                try
                {
                    await ChannelProvider.SendAsync(context, notice.Title, notice.Body, timeout.Token);
                    Report(current, $"最近发送成功 · {DateTime.Now:HH:mm:ss}");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception e) { Report(current, ErrorText(e)); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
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
