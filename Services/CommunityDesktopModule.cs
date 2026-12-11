using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SoulLink.CommunityRuntime;
using SoulLink.ModuleSdk;
using SoulLink.Plugins;

namespace SoulLink.Services;

internal sealed class CommunityDesktopModule : IDesktopSidebarModule
{
    private readonly string _directory;
    private readonly ModulePackageManifest _manifest;
    private volatile Runtime? _runtime;
    private ModuleStatusPage? _page;
    private StackPanel? _visibleRows;
    private sealed record Grant(string AccountId, string User, object Session);

    private sealed class Runtime(string id, CommunityModuleProcess process, CancellationTokenSource lifetime, bool receivesEvents)
    {
        private readonly object _events = new();
        private bool _closed;
        private long _dropped;
        private long _lastSample;
        private volatile Grant? _grant;
        private volatile string? _failure;
        internal Grant? CurrentGrant => _grant;
        internal CommunityModuleProcess Process { get; } = process;
        internal CancellationTokenSource Lifetime { get; } = lifetime;
        internal CancellationToken Token { get; } = lifetime.Token;
        internal string? Failure => _failure;
        internal Task Worker { get; set; } = Task.CompletedTask;
        internal Channel<(Grant Grant, RunClose Run)>? Queue { get; } = receivesEvents
            ? Channel.CreateBounded<(Grant, RunClose)>(new BoundedChannelOptions(64) { SingleReader = true })
            : null;

        internal void Subscribe()
        {
            if (Queue != null) RunRecordStore.LiveRunClosed += OnRunClosed;
        }

        internal void SetGrant(Grant? grant)
        {
            lock (_events)
                if (!_closed) _grant = grant;
        }

        private void OnRunClosed(RunClose run)
        {
            lock (_events)
            {
                if (_closed || _grant is not { } grant ||
                    !string.Equals(grant.User, run.LiveAccount, StringComparison.OrdinalIgnoreCase) ||
                    Queue!.Writer.TryWrite((grant, run))) return;
                long dropped = ++_dropped;
                if ((dropped & (dropped - 1)) != 0) return;
                _lastSample = dropped;
                ApplicationLog.Write("app", $"[Warn] 社区模块 {id} 任务事件队列已满，累计丢弃 {dropped} 条。");
            }
        }

        internal bool Close(string? failure)
        {
            lock (_events)
            {
                if (_closed) return false;
                _closed = true;
                _failure = failure;
                _grant = null;
                if (Queue != null)
                {
                    RunRecordStore.LiveRunClosed -= OnRunClosed;
                    Queue.Writer.TryComplete();
                    if (_dropped > _lastSample)
                        ApplicationLog.Write("app", $"[Warn] 社区模块 {id} 本次运行因任务事件队列满共丢弃 {_dropped} 条。");
                }
                return true;
            }
        }
    }

    private CommunityDesktopModule(string directory, ModulePackageManifest manifest)
        => (_directory, _manifest) = (directory, manifest);
    public string Id => _manifest.Id;
    internal ModuleUiPlacement? UiPlacement => _manifest.UiPlacement;
    internal string? RuntimeFailure => _runtime?.Failure;
    internal bool IsRunning => _runtime is { Failure: null };

    internal static CommunityDesktopModule Load(string directory, string id)
    {
        using var file = File.OpenRead(Path.Combine(directory, ModulePackageManifest.FileName));
        var manifest = ModulePackageManifest.Read(file);
        if (manifest.Id != id || manifest.Experimental) throw new InvalidDataException("模块清单与仓库不匹配。");
        return new(directory, manifest);
    }

    public void Start() => throw new InvalidOperationException("请通过异步模块加载器启动。");

    internal async Task StartAsync()
    {
        if (_runtime != null) throw new InvalidOperationException("模块已启动。");
        var runner = Path.Combine(AppIdentity.ExeDir, "community-runner", "SoulLink.CommunityRunner.exe");
        var lifetime = new CancellationTokenSource();
        CommunityModuleProcess? process = null;
        try
        {
            process = await CommunityModuleProcess.StartAsync(runner, _directory, _manifest, lifetime.Token);
            if (_manifest.Capabilities.Contains(ModuleCapabilities.StatusPage))
            {
                _page = await process.GetStatusPageAsync(lifetime.Token);
                _page.Validate();
            }
            var runtime = new Runtime(Id, process, lifetime, _manifest.Capabilities.Contains(ModuleCapabilities.TaskCompleted));
            _runtime = runtime;
            if (runtime.Queue is { } queue)
            {
                runtime.Worker = DeliverEventsAsync(runtime, queue.Reader);
                runtime.Subscribe();
            }
        }
        catch
        {
            try { if (process != null) await process.DisposeAsync(); }
            finally { lifetime.Dispose(); }
            throw;
        }
    }

    private async Task DeliverEventsAsync(Runtime runtime, ChannelReader<(Grant Grant, RunClose Run)> reader)
    {
        var ct = runtime.Token;
        try
        {
            await foreach (var (grant, run) in reader.ReadAllAsync(ct))
            {
                if (ct.IsCancellationRequested || !ReferenceEquals(runtime.CurrentGrant, grant) ||
                    !ReferenceEquals(RemoteLink.DesktopPluginSession, grant.Session) ||
                    !AccountScope.Accounts().Any(a => a.Id == grant.AccountId && a.UserName == grant.User)) continue;
                var outcome = run.State switch
                {
                    "Finished" => ModuleTaskOutcome.Succeeded,
                    "Failed" => ModuleTaskOutcome.Failed,
                    "Interrupted" => ModuleTaskOutcome.Canceled,
                    _ => ModuleTaskOutcome.Unknown
                };
                string runId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(run.RunId)));
                await runtime.Process.OnTaskCompletedAsync(new(runId, run.GroupName, outcome,
                    DateTimeOffset.FromUnixTimeMilliseconds(run.EndAtMs)), ct);
                if (_page != null && _visibleRows != null && !ct.IsCancellationRequested)
                {
                    var page = await runtime.Process.GetStatusPageAsync(ct);
                    page.Validate();
                    if (!ReferenceEquals(runtime, _runtime) || ct.IsCancellationRequested) continue;
                    _page = page;
                    if (_visibleRows is { } rows) Render(rows);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { await StopAfterFailureAsync(runtime, "任务事件处理", ex); }
        finally { while (reader.TryRead(out _)) { } }
    }

    private async Task StopAfterFailureAsync(Runtime runtime, string stage, Exception exception)
    {
        if (!runtime.Close($"模块{stage}失败，已停止运行。请停用后重新启用。")) return;
        runtime.Lifetime.Cancel();
        LogBus.Warn($"社区模块 {Id} {stage}失败，已停止运行", exception.GetType().Name);
        DesktopPlugins.CommunityRuntimeChanged(this);
        try { await runtime.Process.DisposeAsync(); }
        catch (Exception ex) { LogBus.Warn($"社区模块 {Id} 运行资源释放失败", ex.GetType().Name); }
    }

    public async Task StopAsync()
    {
        var runtime = Interlocked.Exchange(ref _runtime, null);
        _visibleRows = null;
        _page = null;
        if (runtime == null) return;
        if (runtime.Close(null)) runtime.Lifetime.Cancel();
        try { await runtime.Worker; }
        finally
        {
            try { await runtime.Process.DisposeAsync(); }
            finally { runtime.Lifetime.Dispose(); }
        }
    }

    public FrameworkElement CreateLobbyView()
    {
        var content = new StackPanel { Margin = new Thickness(16) };
        var rows = new StackPanel();
        Render(rows);
        content.Children.Add(rows);
        if (_runtime is { Queue: not null, Failure: null } runtime)
        {
            var session = RemoteLink.DesktopPluginSession;
            var grant = runtime.CurrentGrant;
            var selector = new ComboBox
            {
                MinWidth = 160,
                HorizontalAlignment = HorizontalAlignment.Left,
                IsEnabled = session != null,
            };
            selector.Items.Add(new ComboBoxItem { Content = "不共享任务事件" });
            if (session != null && App.Config != null)
                foreach (var account in AccountScope.Accounts())
                    selector.Items.Add(new ComboBoxItem { Content = account.Caption, Tag = account.Id });
            string? authorizedId = grant != null && ReferenceEquals(grant.Session, session) ? grant.AccountId : null;
            selector.SelectedItem = selector.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string?)i.Tag == authorizedId);
            selector.SelectionChanged += (_, _) =>
            {
                var id = (selector.SelectedItem as ComboBoxItem)?.Tag as string;
                var selected = id == null ? null : AccountScope.Accounts().Find(a => a.Id == id);
                runtime.SetGrant(selected != null && ReferenceEquals(runtime, _runtime) &&
                    RemoteLink.DesktopPluginSession is { } currentSession && ReferenceEquals(session, currentSession)
                    ? new(selected.Id, selected.UserName, currentSession) : null);
            };
            content.Children.Add(new TextBlock
            {
                Text = session == null ? "登录 SoulLink 后可向此模块共享任务结束事件" : "向此模块共享任务结束事件的账号",
                Margin = new Thickness(0, 12, 0, 4),
            });
            content.Children.Add(selector);
        }
        return new ScrollViewer { Content = content, Tag = rows };
    }

    public async void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view.Tag is not StackPanel rows) return;
        if (!active) { if (_visibleRows == rows) _visibleRows = null; return; }
        _visibleRows = rows;
        if (_page == null || _runtime is not { Failure: null } runtime) return;
        try
        {
            var page = await runtime.Process.GetStatusPageAsync(runtime.Token);
            page.Validate();
            if (rows != _visibleRows || !ReferenceEquals(runtime, _runtime) || runtime.Token.IsCancellationRequested) return;
            _page = page;
            Render(rows);
        }
        catch (OperationCanceledException) when (runtime.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (runtime.Process.IsClosed) await StopAfterFailureAsync(runtime, "状态读取", ex);
            else if (ReferenceEquals(runtime, _runtime) && rows == _visibleRows)
                LogBus.Warn($"模块 {Id} 状态读取失败", ex.GetType().Name);
        }
    }

    private void Render(StackPanel rows)
    {
        rows.Children.Clear();
        rows.Children.Add(new TextBlock { Text = _page?.Title ?? _manifest.Name, FontSize = 22, FontWeight = FontWeights.Bold });
        if (_page != null)
            foreach (var row in _page.Rows)
                rows.Children.Add(new TextBlock { Text = row.Label + "　" + row.Value, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0,6,0,0) });
    }
}
