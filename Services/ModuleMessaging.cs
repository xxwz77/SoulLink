using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Plugins;
using SoulLink.Relay;

namespace SoulLink.Services;

public sealed record MessagingTarget(string Id, string Name, string User, bool Online)
{
    public string RdpTargetStamp { get; init; } = "";
}
public sealed record MessagingAction(string Id, string Name, string[] Targets);
public interface ISessionPictureMessenger : ISoulLinkDesktopPlugin
{
    Task<DesktopPluginOperationResult> SendScreenshotAsync(string accountId);
}

/// <summary>通讯模块仅使用已配置的会话与快捷动作，通过工作台的授权检查。</summary>
public static partial class ModuleMessaging
{
    private static readonly byte[] RdpStampKey = RandomNumberGenerator.GetBytes(32);
    public static CancellationToken AccountLifetime => RemoteLink.DesktopPluginAccountLifetime;

    /// <summary>只查询已安装的签名发布记录。停用时仍已安装，运行能力另由数据和任务接口核验。</summary>
    public static bool IsModuleInstalled(string moduleId) => IsModuleInstalled(moduleId, requireManual: false);

    /// <summary>requireManual 为 true 时只匹配手动导入的官方模块，不按名称或 ID 前缀推断身份。</summary>
    public static bool IsModuleInstalled(string moduleId, bool requireManual) =>
        DesktopPlugins.IsModuleInstalled(moduleId, requireManual);

    /// <summary>核对当前登录下运行的模块与已启用的安装记录是否一致。切换期间返回 false。</summary>
    public static bool IsModuleRunning(string moduleId, bool requireManual) =>
        DesktopPlugins.IsModuleRunning(moduleId, requireManual);

    /// <summary>安装、启停和切换后重新查询所需状态。模块停止时取消订阅。</summary>
    public static event Action? ModulesChanged
    {
        add => DesktopPlugins.Changed += value;
        remove => DesktopPlugins.Changed -= value;
    }

    public static string ProfileKey
    {
        get
        {
            var profile = RemoteLink.State;
            if (!profile.SignedIn) throw new InvalidOperationException("请先登录 SoulLink。");
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.Endpoint + "\n" + profile.Username)));
        }
    }
    public static event Action<string,string,string>? Notification;
    internal static void Notify(string user, string title, string body)
    {
        if (Notification is not { } handlers) return;
        foreach (Action<string,string,string> handler in handlers.GetInvocationList())
            try { handler(user,title,body); } catch (Exception ex) { App.AppendErrorLog("ModuleMessaging.Notify", ex); }
    }
    internal static Func<string, string, bool, Func<bool>, string?, Task<(bool ok, string msg)>>? SessionOperation;
    internal static Func<string, Func<bool>, CancellationToken, Task<(bool ok, string msg)>>? ScheduledSessionLogin;
    internal static Func<string, string, Func<bool>, string, Task<(bool ok, string msg)>>? SessionRestart;
    internal sealed record RdpTarget(string Id, string User, string Login, string Host, int Port, int SessionId, string? Binding)
    {
        internal static RdpTarget From(Account account) => new(account.Id, account.UserName, account.EffectiveRdpUserName,
            RdpSessionOperation.NormalizeHost(account.RdpHost), account.RdpPort, account.SessionId, account.LanAgentBinding);

        internal string Stamp() => Convert.ToHexString(HMACSHA256.HashData(RdpStampKey, JsonSerializer.SerializeToUtf8Bytes(this)));
    }
    // Only the document entry point crosses the boundary. The active
    // editor owns format checks, unsaved changes and its window lifetime.
    public static void OpenModuleDocument(string moduleId, string? path, Action<string> saved)
    {
        Application.Current.Dispatcher.VerifyAccess();
        if (DesktopPlugins.GetActive(moduleId) is not IServiceProvider provider ||
            provider.GetService(typeof(Action<string, Action<string>>)) is not Action<string?, Action<string>> open)
        {
            var shell = Application.Current.Windows.OfType<SoulLink.Views.MainWindow>().FirstOrDefault(w => w.IsVisible);
            if (shell == null) throw new NotSupportedException("请在模块仓库下载、启用或更新所需的编辑器。");
            shell.ReturnToModuleRepository(moduleId);
            return;
        }
        open(path, saved);
    }

    public static MessagingTarget[] Targets() => Application.Current.Dispatcher.Invoke(WebServer.MessagingTargets);
    public static MessagingTarget[] ScreenshotTargets() => Application.Current.Dispatcher.Invoke(WebServer.MessagingScreenshotTargets);
    public static MessagingAction[] Actions() => Application.Current.Dispatcher.Invoke(WebServer.MessagingActions);
    /// <summary>在任务启动时准备当前官方模块需要的同作者依赖。复用模块仓库的验证、热切换和回退。</summary>
    public static async Task EnsureOfficialDependencyAsync(ISoulLinkDesktopPlugin requester, string moduleId,
        string minimumVersion, string accountId, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, AccountLifetime);
        var token = lifetime.Token;
        var profile = ProfileKey;
        var config = App.Config;
        var account = config.Accounts.SingleOrDefault(a => a.Id == accountId);
        if (account == null || !AccountScope.IsAllowed(account, config)) throw new UnauthorizedAccessException();
        var user = account.UserName;
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (profile != ProfileKey || !ReferenceEquals(config, App.Config) || !config.Accounts.Contains(account) ||
                account.UserName != user || !AccountScope.IsAllowed(account, config) ||
                !ReferenceEquals(DesktopPlugins.GetActive(requester.Id), requester))
                throw new OperationCanceledException();
        }
        await Application.Current.Dispatcher.InvokeAsync(() => DesktopPlugins.EnsureOfficialDependencyAsync(
            requester, moduleId, Version.Parse(minimumVersion), Check, token), DispatcherPriority.Normal, token).Task.Unwrap();
        Check();
    }

    // Only a module's public data contract is exposed. Do not hand out the
    // module instance, private task delegates or its worker binding.
    public static byte[] ModuleData(string moduleId, string operation, string accountId)
    {
        var config = App.Config;
        var account = config.Accounts.SingleOrDefault(x => x.Id == accountId);
        if (account == null || !AccountScope.IsAllowed(account, config)) throw new UnauthorizedAccessException();
        var profile = ProfileKey;
        var module = DesktopPlugins.GetActive(moduleId);
        if (module is not IDesktopDataSource source)
            throw new NotSupportedException($"所需模块未安装或未启用 · {moduleId}");
        var result = source.Snapshot(operation, accountId);
        if (!ReferenceEquals(config, App.Config) || !ReferenceEquals(module, DesktopPlugins.GetActive(moduleId)) ||
            !AccountScope.IsAllowed(account, config) || !config.Accounts.Contains(account) || profile != ProfileKey)
            throw new OperationCanceledException();
        return result;
    }

    /// <summary>Call an explicitly exported, account-scoped task. The delegate is resolved
    /// afresh on each call. Private task operations and other services are not exposed.</summary>
    public static async Task RunModuleTaskAsync(string moduleId, string accountId, string operation, string request,
        Action<string> onEvent, Func<bool> authorized, CancellationToken ct)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(AccountLifetime, ct);
        var token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        var profile = ProfileKey;
        var cfg = App.Config;
        var account = cfg.Accounts.SingleOrDefault(a => a.Id == accountId);
        if (account == null || !AccountScope.IsAllowed(account, cfg) || !authorized())
            throw new UnauthorizedAccessException();
        var module = DesktopPlugins.GetActive(moduleId);
        if (module is not IDesktopTaskModule || module is not IServiceProvider provider ||
            provider.GetService(typeof(Func<string, string, string, Action<string>, Func<bool>, CancellationToken, Task>))
                is not Func<string, string, string, Action<string>, Func<bool>, CancellationToken, Task> run)
            throw new NotSupportedException("请检查目标模块是否已启用并支持任务调用。");
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(cfg, App.Config) &&
            ReferenceEquals(module, DesktopPlugins.GetActive(moduleId)) && cfg.Accounts.Contains(account) &&
            account.Id == accountId && AccountScope.IsAllowed(account, cfg) && profile == ProfileKey && authorized();
        if (!Current()) throw new OperationCanceledException(token);
        await run(accountId, operation, request, value => { if (Current()) onEvent(value); }, Current, token)
            .ConfigureAwait(false);
        if (!Current()) throw new OperationCanceledException(token);
    }

    public static async Task<string> RunAsync(string id, Func<string,bool> grants, CancellationToken ct)
        => await WebServer.RunMessagingActionAsync(id,grants,ct).ConfigureAwait(false);

    public static async Task<string> SetRdpAsync(string id, bool start, Func<bool> grants, CancellationToken ct)
        => (await SetRdpResultAsync(id, start, grants, ct, start ? null : GetRdpLogoffStamp(id)).ConfigureAwait(false)).Message;

    public static string? GetRdpLogoffStamp(string id)
        => GetRdpLogoffStamp(id, requireLocalLogin: false);

    public static string? GetRdpRestartStamp(string id)
        => GetRdpLogoffStamp(id, requireLocalLogin: true);

    private static string? GetRdpLogoffStamp(string id, bool requireLocalLogin)
    {
        var target = Application.Current.Dispatcher.Invoke(() => WebServer.MessagingRdpAccount(id) is { } account ? RdpTarget.From(account) : null);
        if (target == null) return null;
        if (target.Binding is { Length: 64 }) return requireLocalLogin ? null : RdpLogoffStamp(target, null);
        if (!RdpSessionOperation.IsLocalHost(target.Host)) return null;
        var (session, error) = RdpSessionOperation.FindLocal(target.User, target.Login, target.SessionId);
        return error == null && (!requireLocalLogin || session != null) ? RdpLogoffStamp(target, session) : null;
    }

    internal static string RdpLogoffStamp(RdpTarget target, RdpSessionOperation.Session? session)
        => Convert.ToHexString(HMACSHA256.HashData(RdpStampKey, JsonSerializer.SerializeToUtf8Bytes(new
        {
            Target = target.Stamp(), SessionId = session?.Id, Owner = session?.OwnerSid, LogonTime = session?.LogonTime
        })));

    public static async Task<(bool Completed, string Message)> SetRdpResultAsync(string id, bool start, Func<bool> grants,
        CancellationToken ct, string? expectedLogoffStamp)
    {
        var dispatcher = Application.Current.Dispatcher;
        var operation = SessionOperation;
        RdpTarget? Current() => dispatcher.Invoke(() => WebServer.MessagingRdpAccount(id) is { } account ? RdpTarget.From(account) : null);
        var target = Current();
        if (target == null || id == PrimarySessionRemote.AccountId || operation == null)
            throw new InvalidOperationException("只能对已授权的 RDP 会话执行此操作。");
        bool Allowed() => !ct.IsCancellationRequested && QuickActionPlan.IsAuthorized(grants) && Current() == target;
        if (!Allowed()) throw new InvalidOperationException("会话授权已变更。");
        if (!start && string.IsNullOrEmpty(expectedLogoffStamp))
            return (false, "无法核实要注销的 RDP 会话，请重新发送「注销RDP」。");
        return await operation(id, target.User, start, Allowed, expectedLogoffStamp).ConfigureAwait(false);
    }

    public static async Task<(bool Completed, string Message)> RestartRdpResultAsync(string id, Func<bool> grants,
        CancellationToken ct, string expectedLogoffStamp)
    {
        var dispatcher = Application.Current.Dispatcher;
        var restart = SessionRestart;
        RdpTarget? Current() => dispatcher.Invoke(() => WebServer.MessagingRdpAccount(id) is { } account ? RdpTarget.From(account) : null);
        var target = Current();
        if (target == null || id == PrimarySessionRemote.AccountId || target.Binding is { Length: 64 } ||
            !RdpSessionOperation.IsLocalHost(target.Host) || restart == null)
            return (false, "无法核实本机 RDP 会话，未执行重启。");
        bool Allowed() => !ct.IsCancellationRequested && QuickActionPlan.IsAuthorized(grants) && Current() == target;
        if (string.IsNullOrWhiteSpace(expectedLogoffStamp) || !Allowed())
            return (false, "会话或授权已变更，未执行重启。");
        return await restart(id, target.User, Allowed, expectedLogoffStamp).ConfigureAwait(false);
    }

    public static Task<byte[]> CaptureAsync(string id, Func<bool> grants, CancellationToken ct)
        => CaptureMessagingAsync(id, grants, ct, waitForRelay: false);

    public static Task<byte[]> CaptureWhenReadyAsync(string id, Func<bool> grants, CancellationToken ct)
        => CaptureMessagingAsync(id, grants, ct, waitForRelay: true);

    private static async Task<byte[]> CaptureMessagingAsync(string id, Func<bool> grants, CancellationToken ct, bool waitForRelay)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, AccountLifetime);
        var frame = await CaptureSessionAsync(id, grants, waitForRelay, expectedSession: null,
            forAutomation: false, userTag: "", trigger: "", lifetime.Token).ConfigureAwait(false);
        return frame.Jpeg;
    }

    internal static async Task<string> SaveConsoleScreenshotAsync(string id, RdpSessionOperation.Session login,
        string userTag, Func<bool> authorized, CancellationToken ct)
    {
        // Keep the console on the sub-session path. Only automation can capture the primary desktop here.
        if (id == PrimarySessionRemote.AccountId || login.Id <= 0 || login.Id == SessionService.CurrentSessionId ||
            login is not { Protocol: 2, State: "Active", LogonTime: > 0 })
            throw new InvalidOperationException("请选择已连接的本机 RDP 子会话。");
        string path = "";
        await CaptureSessionAsync(id, authorized, waitForRelay: false, expectedSession: login.Id,
            forAutomation: false, userTag, "手动截图-" + Guid.NewGuid().ToString("N")[..8],
            ct, login, saved => path = saved).ConfigureAwait(false);
        return path;
    }

    internal static async Task SaveAutomationScreenshotAsync(string id, int sessionId, string userTag,
        string trigger, Func<bool> authorized, CancellationToken ct)
        => await CaptureSessionAsync(id, authorized, waitForRelay: false, expectedSession: sessionId,
            forAutomation: true, userTag, trigger, ct).ConfigureAwait(false);

    private sealed record ScreenshotIdentity(RdpTarget Target, int Session, long LogonTime, string OwnerSid);

    private static async Task<SessionStillCapture.Frame> CaptureSessionAsync(string id, Func<bool> grants,
        bool waitForRelay, int? expectedSession, bool forAutomation, string userTag, string trigger, CancellationToken ct,
        RdpSessionOperation.Session? consoleLogin = null, Action<string>? onSaved = null)
    {
        ArgumentNullException.ThrowIfNull(grants);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(waitForRelay ? TimeSpan.FromSeconds(20) : SessionStillCapture.Limit);
        ct = deadline.Token;
        var dispatcher = Application.Current.Dispatcher;
        bool primary = id == PrimarySessionRemote.AccountId;
        RdpTarget? Configured() => primary
            ? !AccountScope.OnlyAutomationAccounts(App.Config)
                ? new(id, SessionService.CurrentUser, "", "", 0, 0, null) : null
            : WebServer.MessagingScreenshotAccount(id, forAutomation) is { } account
                ? RdpTarget.From(account) with { SessionId = 0 } : null;
        var target = await dispatcher.InvokeAsync(() => QuickActionPlan.IsAuthorized(grants) ? Configured() : null,
            DispatcherPriority.Send, ct).Task.ConfigureAwait(false);
        if (target == null)
            throw new InvalidOperationException("没有该本机账号的截图权限。");

        ScreenshotIdentity? TargetSession()
        {
            int? session = primary ? PrimarySessionRemote.GetLocalScreenshotSession() : AccountStateCenter.Get(id)?.SessionId;
            if (session is not > 0 || (expectedSession.HasValue && session != expectedSession)) return null;
            var sid = RdpSessionOperation.ResolveOwner(target.User);
            if (sid == null || !QuickActionPlan.MatchesSessionOwner(session.Value, sid)
                || WtsSessionQuery.ReadIdentity(session.Value) is not { LogonTime: > 0 } identity)
                return null;
            if (consoleLogin != null && (identity.LogonTime != consoleLogin.LogonTime || sid != consoleLogin.OwnerSid ||
                identity is not { State: "Active", Protocol: 2 })) return null;
            return new(target, session.Value, identity.LogonTime, sid);
        }

        bool ConfiguredAndGranted() => !ct.IsCancellationRequested
            && dispatcher.Invoke(() => Configured() == target && QuickActionPlan.IsAuthorized(grants),
                DispatcherPriority.Send, ct);

        var elapsed = Stopwatch.StartNew();
        ScreenshotIdentity? pinned = null;
        RelayClient? relay;
        bool localDesktop = primary;
        do
        {
            if (!ConfiguredAndGranted()) throw new OperationCanceledException("会话或截图授权已变更。");
            var current = TargetSession();
            if (pinned != null && current != pinned) throw new OperationCanceledException("目标 Windows 登录已变更。");
            pinned ??= current;
            localDesktop = primary || (forAutomation && pinned != null
                && PrimarySessionRemote.GetLocalScreenshotSession() == pinned.Session
                && RdpSessionOperation.ResolveOwner(SessionService.CurrentUser) == pinned.OwnerSid);
            relay = pinned == null || localDesktop ? null : RelayClient.FindLiveBySession(pinned.Session);
            if (pinned != null && (localDesktop || relay?.AccountId == id)) break;
            if (!waitForRelay || elapsed.Elapsed >= TimeSpan.FromSeconds(12))
                throw new InvalidOperationException(pinned == null ? "目标 Windows 会话尚未上线。" : "会话采集代理尚未就绪。");
            await Task.Delay(150, ct).ConfigureAwait(false);
        } while (true);

        ScreenshotIdentity session = pinned!;
        bool Allowed() => ConfiguredAndGranted() && TargetSession() == session;
        Task<SessionStillCapture.Frame> CaptureFrame() => localDesktop
            ? Task.Run(() =>
            {
                if (!Allowed()) throw new OperationCanceledException("会话或截图授权已变更。");
                return SessionRecorder.CaptureStillFrame(75, ct);
            }, ct)
            : relay!.CaptureStillAsync(id, new SecurityIdentifier(session.OwnerSid), session.LogonTime, Allowed, ct);

        SessionStillCapture.Frame frame;
        for (int attempt = 1; ; attempt++)
        {
            if (!Allowed()) throw new OperationCanceledException("会话或截图授权已变更。");
            try
            {
                frame = await CaptureFrame().ConfigureAwait(false);
                break;
            }
            catch (SessionStillCapture.CaptureException ex) when (waitForRelay && ex.WaitingForPixels
                && attempt < 6 && elapsed.Elapsed < TimeSpan.FromSeconds(17))
            {
                // The command pipe can be ready before Windows paints the first desktop frame.
                await Task.Delay(TimeSpan.FromMilliseconds(700), ct).ConfigureAwait(false);
            }
        }
        if (!Allowed()) throw new OperationCanceledException("会话或截图授权已变更。");
        if (!SessionStillCapture.IsJpeg(frame.Jpeg)) throw new InvalidOperationException("目标未返回可用的 JPEG 截图。");
        if (forAutomation || consoleLogin != null)
        {
            if (!SessionRecorder.SaveStillFrame(frame, userTag, trigger, session.Session, out string path, out string error))
                throw new InvalidOperationException("无法保存截图：" + error);
            onSaved?.Invoke(path);
        }
        return frame;
    }
}

public static partial class WebServer
{
    internal static Account? MessagingRdpAccount(string id)
    {
        var cfg = App.Config;
        if (id == PrimarySessionRemote.AccountId) return null;
        var account = AccountScope.Accounts(cfg).SingleOrDefault(candidate => candidate.Id == id);
        return account != null && CanMessageRdpAccount(cfg, account) ? account : null;
    }

    private static bool CanMessageRdpAccount(AppConfig config, Account account) =>
        WorkbenchCanControl(config, account.Id) && !AccountScope.IsPrimaryUser(account);

    internal static MessagingTarget[] MessagingTargets()
    {
        var cfg = App.Config;
        var targets = AccountScope.Accounts(cfg).Where(a => CanMessageRdpAccount(cfg, a)).Select(a =>
            new MessagingTarget(a.Id, a.Caption, a.UserName, AccountScope.IsLanAgentPaired(a)
                ? LanAgentHost.Online(a.Id) : AccountStateCenter.Get(a.Id)?.HasSession == true)
            { RdpTargetStamp = ModuleMessaging.RdpTarget.From(a).Stamp() }).ToList();
        if (WorkbenchPrimary(cfg,true) is { } main)
            targets.Insert(0,new(main.Id,main.Caption,main.UserName,true));
        return targets.ToArray();
    }

    internal static Account? MessagingScreenshotAccount(string id, bool includeConsoleAccount = false)
        => WorkbenchAccount(App.Config, id) is { } account
            && (includeConsoleAccount || !AccountScope.IsPrimaryUser(account)) && !LanAgentHost.IsPaired(id)
            && RdpSessionOperation.UsesLocalSession(account.RdpHost, AccountScope.IsLanAgentPaired(account)) ? account : null;

    internal static MessagingTarget[] MessagingScreenshotTargets()
    {
        var config = App.Config;
        var targets = AccountScope.Accounts(config).Where(account => MessagingScreenshotAccount(account.Id) != null)
            .Select(account => new MessagingTarget(account.Id, account.Caption, account.UserName,
                AccountStateCenter.Get(account.Id)?.HasSession == true)
                { RdpTargetStamp = ModuleMessaging.RdpTarget.From(account).Stamp() })
            .ToList();
        if (!AccountScope.OnlyAutomationAccounts(config) && PrimarySessionRemote.GetLocalScreenshotSession() is not null)
            targets.Insert(0, new(PrimarySessionRemote.AccountId, "主会话", SessionService.CurrentUser, true));
        return targets.ToArray();
    }
    internal static MessagingAction[] MessagingActions() => App.Config.Actions.Where(a =>
        WorkbenchCanAccessAction(App.Config,a,true,write:true)).Select(a =>
        new MessagingAction(a.Id,a.Name,WorkbenchActionTargetIds(a).ToArray())).ToArray();

    internal static async Task<string> RunMessagingActionAsync(string id, Func<string,bool> grants, CancellationToken ct)
    {
        var dispatcher = Application.Current.Dispatcher;
        var (cfg, action, revision) = dispatcher.Invoke(() =>
        {
            var config = App.Config;
            var item = FindWorkbenchAction(config,id) ?? throw new InvalidOperationException("快捷动作不存在。");
            return (config,item,JsonSerializer.Serialize(item,WorkbenchJson));
        });
        bool Authorized() => !ct.IsCancellationRequested && dispatcher.Invoke(() =>
            ReferenceEquals(cfg,App.Config) && FindWorkbenchAction(cfg,id) is { } current &&
            WorkbenchCanAccessAction(cfg,current,true,write:true) && WorkbenchActionTargetIds(current).All(grants) &&
            JsonSerializer.Serialize(current,WorkbenchJson) == revision);
        if (!Authorized()) throw new InvalidOperationException("未获此动作全部目标会话的授权。");
        var result = await ActionService.ExecuteQuickActionAsync(action,cfg,ct,Authorized).ConfigureAwait(false);
        return result.Ok ? "已执行 · " + action.Name : "执行失败 · " + action.Name;
    }
}
