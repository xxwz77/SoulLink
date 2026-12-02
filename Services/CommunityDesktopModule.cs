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
    private CommunityModuleProcess? _process;
    private ModuleStatusPage? _page;
    private StackPanel? _visibleRows;
    private sealed record Grant(string AccountId, string User, object Session);
    private volatile Grant? _grant;
    private Channel<(Grant Grant, RunClose Run)>? _queue;
    private CancellationTokenSource? _life;
    private Task _worker = Task.CompletedTask;

    private CommunityDesktopModule(string directory, ModulePackageManifest manifest)
        => (_directory, _manifest) = (directory, manifest);
    public string Id => _manifest.Id;
    internal ModuleUiPlacement? UiPlacement => _manifest.UiPlacement;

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
        var runner = Path.Combine(AppIdentity.ExeDir, "community-runner", "SoulLink.CommunityRunner.exe");
        _life = new();
        _process = await CommunityModuleProcess.StartAsync(runner, _directory, _manifest, _life.Token);
        if (_manifest.Capabilities.Contains(ModuleCapabilities.StatusPage))
        {
            _page = await _process.GetStatusPageAsync(_life.Token);
            _page.Validate();
        }
        if (_manifest.Capabilities.Contains(ModuleCapabilities.TaskCompleted))
        {
            _queue = Channel.CreateBounded<(Grant, RunClose)>(64);
            _worker = DeliverEventsAsync(_process, _queue.Reader, _life.Token);
            RunRecordStore.LiveRunClosed += OnRunClosed;
        }
    }

    private void OnRunClosed(RunClose run)
    {
        var grant = _grant;
        if (grant != null && string.Equals(grant.User, run.LiveAccount, StringComparison.OrdinalIgnoreCase))
            _queue?.Writer.TryWrite((grant, run));
    }

    private async Task DeliverEventsAsync(CommunityModuleProcess process,
        ChannelReader<(Grant Grant, RunClose Run)> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var (grant, run) in reader.ReadAllAsync(ct))
            {
                if (ct.IsCancellationRequested || _grant != grant || RemoteLink.DesktopPluginSession != grant.Session ||
                    !AccountScope.Accounts().Any(a => a.Id == grant.AccountId && a.UserName == grant.User)) continue;
                var outcome = run.State switch
                {
                    "Finished" => ModuleTaskOutcome.Succeeded,
                    "Failed" => ModuleTaskOutcome.Failed,
                    "Interrupted" => ModuleTaskOutcome.Canceled,
                    _ => ModuleTaskOutcome.Unknown
                };
                string runId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(run.RunId)));
                await process.OnTaskCompletedAsync(new(runId, run.GroupName, outcome,
                    DateTimeOffset.FromUnixTimeMilliseconds(run.EndAtMs)), ct);
                if (_page != null && _visibleRows != null && !ct.IsCancellationRequested)
                {
                    _page = await process.GetStatusPageAsync(ct);
                    _page.Validate();
                    if (_visibleRows != null) Render(_visibleRows);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) { LogBus.Warn($"模块 {Id} 的任务事件订阅已停止", e.GetType().Name); }
    }

    public async Task StopAsync()
    {
        RunRecordStore.LiveRunClosed -= OnRunClosed;
        _grant = null;
        _visibleRows = null;
        _queue?.Writer.TryComplete();
        _life?.Cancel();
        try { await _worker; }
        finally
        {
            if (_process != null) await _process.DisposeAsync();
            _process = null;
            _life?.Dispose();
            _life = null;
        }
    }

    public FrameworkElement CreateLobbyView()
    {
        var content = new StackPanel { Margin = new Thickness(16) };
        var rows = new StackPanel();
        Render(rows);
        content.Children.Add(rows);
        if (_queue != null)
        {
            var session = RemoteLink.DesktopPluginSession;
            var grant = _grant;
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
                _grant = selected != null && RemoteLink.DesktopPluginSession is { } currentSession && _process != null
                    ? new(selected.Id, selected.UserName, currentSession) : null;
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
        if (_page == null || _process == null || _life == null) return;
        var process = _process;
        try
        {
            var page = await process.GetStatusPageAsync(_life.Token);
            page.Validate();
            if (rows != _visibleRows || process != _process) return;
            _page = page;
            Render(rows);
        }
        catch (Exception e) { if (rows == _visibleRows) LogBus.Warn($"模块 {Id} 状态读取失败", e.GetType().Name); }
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
