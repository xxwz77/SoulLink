using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using SoulLink.Services;

namespace SoulLink.Plugins.BgiTaskEdit;

public sealed class BgiTaskEditPlugin : IDesktopSidebarModule
{
    private EditorView? _editor;
    public string Id => DesktopPlugins.BgiTaskEditId;
    public void Start() { }
    public FrameworkElement CreateLobbyView() => _editor ??= new EditorView();
    public void SetLobbyViewActive(FrameworkElement view, bool active)
    {
        if (view is not EditorView editor) return;
        if (active) editor.Open();
        else if (editor.InUse) editor.ReleaseIfSaved();
    }

    public bool TrySuspendForUpdate() => _editor?.InUse != true;
    public void ResumeAfterFailedUpdate() { }

    public Task StopAsync()
    {
        var editor = _editor;
        _editor = null;
        if (editor == null) return Task.CompletedTask;
        if (!editor.Dispatcher.CheckAccess()) return editor.Dispatcher.InvokeAsync(editor.Close).Task;
        editor.Close();
        return Task.CompletedTask;
    }
}

internal sealed class EditorView : Grid
{
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 460 };
    private readonly Button _retry = new() { Content = "重试", Margin = new Thickness(0, 12, 0, 0),
        HorizontalAlignment = HorizontalAlignment.Center };
    private readonly StackPanel _notice = new() { HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center };
    private WebHost.OfficialRelayLease? _lease;
    private CancellationTokenSource? _opening;
    private FrameworkElement? _browser;
    private int _activation;
    internal bool InUse => _opening != null;

    public EditorView()
    {
        _retry.SetResourceReference(StyleProperty, "GhostButton");
        _retry.Click += (_, _) => Open();
        _notice.Children.Add(_message);
        _notice.Children.Add(_retry);
        Children.Add(_notice);
    }

    // A running single-file host can lose access to its embedded dependencies
    // when its on-disk image is replaced. Keep the pair in this module context.
    private static readonly Lazy<bool> BrowserLibraries = new(() =>
    {
        var assembly = typeof(EditorView).Assembly;
        var context = AssemblyLoadContext.GetLoadContext(assembly)!;
        foreach (var name in new[] { "Microsoft.Web.WebView2.Core.dll", "Microsoft.Web.WebView2.Wpf.dll" })
        {
            using var source = assembly.GetManifestResourceStream(name) ?? throw new InvalidDataException(name);
            context.LoadFromStream(source);
        }
        return true;
    });

    internal void Open()
    {
        _activation++;
        if (InUse) return;
        try
        {
            _ = BrowserLibraries.Value;
            OpenBrowser();
        }
        catch (Exception ex)
        {
            Failed("无法加载编辑器组件，请在模块仓库重新安装 BGI 任务编辑。", ex.GetType().Name);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async void OpenBrowser()
    {
        _message.Text = "正在打开 BGI 任务编辑器…";
        _notice.Visibility = Visibility.Visible;
        _retry.Visibility = Visibility.Collapsed;
        _opening = new();
        var token = _opening.Token;
        string failure = "无法连接本机任务编辑器。请确认已安装完整的 SoulLink，并重试。";
        try
        {
            _lease = WebHost.UseOfficialRelay();
            int port = _lease.GetBackendPort(taskEdit: true, token);
            if (port == 0 || !await WebHost.WaitForManagedTaskEditAsync(port, token))
            {
                if (!token.IsCancellationRequested) Failed(failure, "relay-unavailable");
                return;
            }
            if (token.IsCancellationRequested) return;
            failure = "无法打开任务编辑器。请确认已安装 Microsoft Edge WebView2 Runtime，并重试。";
            var browser = new WebView2
            {
                CreationProperties = new CoreWebView2CreationProperties
                {
                    UserDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "SoulLink", "BgiTaskEdit"),
                    IsInPrivateModeEnabled = true,
                },
            };
            _browser = browser;
            AutomationProperties.SetName(browser, "BGI 任务编辑");
            Children.Add(browser);
            await browser.EnsureCoreWebView2Async();
            if (token.IsCancellationRequested) return;
            var core = browser.CoreWebView2;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsWebMessageEnabled = false;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (token.IsCancellationRequested || !WebHost.HasManagedTaskEdit(port) ||
                    !DesktopPlugins.IsModuleRunning(DesktopPlugins.BgiTaskEditId) ||
                    !EditorAddress.IsEditorResource(e.Request.Uri, port))
                {
                    e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Forbidden", "");
                    return;
                }
                // Loopback cookies are shared across ports. Authorize this request only.
                e.Request.Headers.SetHeader("X-SoulLink-Desktop-Editor", "1");
                e.Request.Headers.SetHeader("Cookie", "soullink_sid=" + WebServer.EnsureAuthToken());
            };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.FrameNavigationStarting += (_, e) => e.Cancel = true;
            core.NavigationStarting += (_, e) =>
            {
                var target = EditorAddress.Resolve(e.Uri, port);
                if (token.IsCancellationRequested || target == null || !WebHost.HasManagedTaskEdit(port))
                    e.Cancel = true;
                else if (target != e.Uri)
                {
                    e.Cancel = true;
                    core.Navigate(target);
                }
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (token.IsCancellationRequested || e.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
                if (e.IsSuccess && e.HttpStatusCode == 200)
                {
                    _notice.Visibility = Visibility.Collapsed;
                    ApplicationLog.Write(DesktopPlugins.BgiTaskEditId, "operation=open result=ready");
                }
                else
                {
                    string reason = $"navigation-{e.WebErrorStatus} status={e.HttpStatusCode}";
                    _ = Dispatcher.InvokeAsync(() =>
                    {
                        if (!token.IsCancellationRequested) Failed("任务编辑页面加载失败，请确认模块已启用并重试。", reason);
                    });
                }
            };
            core.Navigate($"http://127.0.0.1:{port}/taskedit/?frame=1");
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Failed(failure, ex.GetType().Name);
        }
    }

    private void Failed(string message, string reason)
    {
        ApplicationLog.Write(DesktopPlugins.BgiTaskEditId, $"operation=open result=failed reason={reason}");
        Close();
        _message.Text = message;
        _notice.Visibility = _retry.Visibility = Visibility.Visible;
    }

    internal async void ReleaseIfSaved()
    {
        int activation = ++_activation;
        try
        {
            // The repository removes the page on navigation. Retain unsaved edits until the user returns.
            if (_browser is WebView2 { CoreWebView2: { } core } &&
                await core.ExecuteScriptAsync("!!(window.onbeforeunload || window.TE?.app?.saving)") == "true") return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        if (activation == _activation) Close();
    }

    internal void Close()
    {
        _activation++;
        _opening?.Cancel();
        _opening?.Dispose();
        _opening = null;
        if (_browser is { } browser)
        {
            _browser = null;
            Children.Remove(browser);
            ((IDisposable)browser).Dispose();
        }
        _lease?.Dispose();
        _lease = null;
    }
}
