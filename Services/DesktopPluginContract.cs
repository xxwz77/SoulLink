using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace SoulLink.Plugins;

public interface ISoulLinkDesktopPlugin
{
    string Id { get; }
    void Start();
    Task StopAsync();
    FrameworkElement CreateLobbyView();
    void SetLobbyViewActive(FrameworkElement view, bool active);
}

/// <summary>启用时将模块的主视图加入桌面侧栏。</summary>
public interface IDesktopSidebarModule : ISoulLinkDesktopPlugin { }

public interface ISoulLinkRdpModule : ISoulLinkDesktopPlugin
{
    string? PackageDirectory { get; }
    bool SupportsCpuGfx => false;
    bool SupportsConfiguredLocalGfx => false;
    void BindVerifiedPackage(string directory);
    IDisposable? RegisterConnection(Func<Task> retire);
}

public interface IOfficialDataModule : ISoulLinkDesktopPlugin
{
    CancellationToken ActivityToken { get; }
}

public interface IMojanWorkbenchPlugin
{
    object ReadWorkbench(string username);
    string WorkbenchRevision(string username);
    object SaveWorkbench(string username, JsonElement plan, string? revision);
    Task<DesktopPluginOperationResult> RunWorkbenchAsync(string username, string operation, Func<bool> mayRun);
}

public sealed record DesktopPluginOperationResult(bool Ok, string Message);

public interface IDesktopPluginWebContent
{
    DesktopPluginWebPage WebPage { get; }
}

public sealed record DesktopPluginWebPage(string Styles, string Navigation, string Markup, string Script);
