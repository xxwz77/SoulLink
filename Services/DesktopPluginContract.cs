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

/// <summary>
/// 有活动连接或不可中断任务的模块可暂缓热切换。返回 false 时保持正常工作，
/// 宿主会再次尝试。返回 true 后暂停接收新工作，等待停止或切换失败后恢复。
/// 其他模块直接通过 StopAsync 释放资源并切换。
/// </summary>
public interface IDesktopModuleUpdateGuard
{
    bool TrySuspendForUpdate();
    void ResumeAfterFailedUpdate();
}

public interface ISoulLinkRdpModule : ISoulLinkDesktopPlugin
{
    string? PackageDirectory { get; }
    bool SupportsCpuGfx => false;
    bool SupportsConfiguredLocalGfx => false;
    void BindVerifiedPackage(string directory);
    IDisposable? RegisterConnection(Func<Task> retire);
}

[Flags]
public enum RdpRenderer { None = 0, Gpu = 1, CpuGfx = 2, Bitmap = 4 }

public readonly record struct RdpGraphicsDevice(string Key, string Model);
public readonly record struct RdpGraphicsOption(string Key, string Label, string Description);

/// <summary>模块决定渲染顺序。宿主限制为当前操作内未尝试过的模式，并独立核验登录。</summary>
public interface ISoulLinkRdpGraphicsPolicy
{
    string CpuOptionName { get; }
    string CpuOptionDescription { get; }
    RdpRenderer NextRenderer(RdpRenderer current, RdpRenderer tried);
    bool IsGraphicsFailure(uint nativeStatus);
    string? DescribeFailure(uint nativeStatus);
}

/// <summary>宿主提供已核实的设备列表及当前编码，模块决定偏好、选项和显示文案。</summary>
public interface ISoulLinkRdpDevicePolicy
{
    string DefaultDevice { get; }
    string ResolveDevice(string? saved);
    RdpGraphicsOption[] DeviceOptions(RdpGraphicsDevice[] adapters);
    string DescribeGraphics(string? adapter, uint codecs);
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
