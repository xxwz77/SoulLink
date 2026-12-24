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

/// <summary>为联机大厅提供附加页签。切换时复用模块视图，空键表示模块默认页。</summary>
public interface IDesktopLobbyTabs : ISoulLinkDesktopPlugin
{
    System.Collections.Generic.IReadOnlyDictionary<string, string> LobbyTabs { get; }
    void SelectLobbyTab(FrameworkElement view, string? key);
}

/// <summary>启用时将模块的主视图加入桌面侧栏。</summary>
public interface IDesktopSidebarModule : ISoulLinkDesktopPlugin { }

/// <summary>独立侧栏页，按声明顺序展示同一作者、同一分类中已启用的模块。名称来自签名发布条目。</summary>
public interface IDesktopSidebarGroup : IDesktopSidebarModule
{
    /// <summary>在需要的位置加入本模块 ID 可显示自身设置页。不能嵌套其他侧栏组。</summary>
    System.Collections.Generic.IReadOnlyList<string> PageModuleIds { get; }
}

/// <summary>从已启用的模块取得一次性数据副本。接收方负责按约定的版本校验数据。</summary>
public interface IDesktopDataSource : ISoulLinkDesktopPlugin
{
    byte[] Snapshot(string operation, string accountId);
}

/// <summary>受信任的桌面模块可按本机绑定启动已配置的子用户会话，不接触凭据。</summary>
public interface IDesktopLocalSessionModule : ISoulLinkDesktopPlugin
{
    void BindLocalSessions(IDesktopLocalSessions host);
}

public interface IDesktopLocalSessions
{
    string ModuleDataDirectory { get; }
    Task<DesktopLocalSessionTarget[]> GetTargetsAsync(CancellationToken ct);
    /// <summary>仅连接本机子账号。授权回调在连接期间反复检查，须同步返回且不可阻塞 UI。</summary>
    Task<DesktopLocalSessionResult> ConnectAsync(string accountId, string revision, Func<bool> authorized, CancellationToken ct);
}

public sealed record DesktopLocalSessionTarget(string Id, string Label, string Revision);
/// <summary>Unknown 表示已交给桌面处理但未能确认，调用方必须保留防重记录。</summary>
public enum DesktopLocalSessionOutcome { NotStarted, Connected, Unknown }
public sealed record DesktopLocalSessionResult(DesktopLocalSessionOutcome Outcome, string Message);

/// <summary>签名模块仅能启动自己发布包内的工作进程。管道与登录身份由宿主核验。</summary>
public interface IDesktopWorkerModule : ISoulLinkDesktopPlugin
{
    void BindWorker(IDesktopSessionWorker worker);
}

public interface IDesktopSessionWorker
{
    // Optional IServiceProvider service for packages with a signed worker/SoulLink.Coordinator
    // executable. Func<string, Func<bool>, Func<Stream,int,string,CancellationToken,Task>,
    // CancellationToken,Task> has the same lifetime and authorization as RunAsync. The extra
    // arguments are the coordinator PID and one-use pipe name for this verified session worker.
    // The coordinator receives "endpoint workerPid sessionId sid" lines on stdin; EOF retires it.
    // Both ends must verify the peer before exchanging any task data.
    bool ExperimentalEnabled { get; }
    Task RunAsync(string accountId, Func<bool> authorized,
        Func<System.IO.Stream, CancellationToken, Task> communicate, CancellationToken ct);
}

/// <summary>模块间按名称调用已启用的任务，业务协议由两端模块协商。</summary>
public interface IDesktopTaskModule : ISoulLinkDesktopPlugin
{
    Task ExecuteAsync(string accountId, string operation, string request, Action<string> onEvent,
        Func<bool> authorized, CancellationToken ct);
}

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
    /// <summary>按连接取值。轮询停滞指连续未完成轮询，静止桌面或停传仍会完成轮询。零保持旧模块行为。</summary>
    TimeSpan PollStallTimeout => TimeSpan.Zero;
    /// <summary>本地画面提交延迟警告。仅用于诊断和重试本地绘制，不允许据此断开或登录。</summary>
    TimeSpan PresentationWarningDelay => TimeSpan.Zero;
    /// <summary>允许为当前签名包的原生连接协商独立的输入唤醒信号。</summary>
    bool SupportsInputWake => false;
    /// <summary>无法唤醒时，前台手动接管期间单次收帧的等待预算。零沿用宿主常规等待。</summary>
    TimeSpan ManualInputPollTimeout => TimeSpan.Zero;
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
    /// <summary>首帧后仍允许同一次操作切换渲染器的时长。仅限已核实的图形故障，零沿用原行为。</summary>
    TimeSpan StartupRecoveryWindow => TimeSpan.Zero;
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
