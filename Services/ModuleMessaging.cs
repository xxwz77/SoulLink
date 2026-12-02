using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Models;
using SoulLink.Plugins;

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
public static class ModuleMessaging
{
    private static readonly byte[] RdpStampKey = RandomNumberGenerator.GetBytes(32);
    public static CancellationToken AccountLifetime => RemoteLink.DesktopPluginAccountLifetime;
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
    internal static Func<string,string,bool,Func<bool>,Task<(bool ok,string msg)>>? SessionOperation;
    internal sealed record RdpTarget(string Id, string User, string Login, string Host, int Port, int SessionId, string? Binding)
    {
        internal static RdpTarget From(Account account) => new(account.Id, account.UserName, account.EffectiveRdpUserName,
            RdpSessionOperation.NormalizeHost(account.RdpHost), account.RdpPort, account.SessionId, account.LanAgentBinding);

        internal string Stamp() => Convert.ToHexString(HMACSHA256.HashData(RdpStampKey, JsonSerializer.SerializeToUtf8Bytes(this)));
    }
    public static MessagingTarget[] Targets() => Application.Current.Dispatcher.Invoke(WebServer.MessagingTargets);
    public static MessagingAction[] Actions() => Application.Current.Dispatcher.Invoke(WebServer.MessagingActions);
    public static async Task<string> RunAsync(string id, Func<string,bool> grants, CancellationToken ct)
        => await WebServer.RunMessagingActionAsync(id,grants,ct).ConfigureAwait(false);

    public static async Task<string> SetRdpAsync(string id, bool start, Func<bool> grants, CancellationToken ct)
    {
        var dispatcher = Application.Current.Dispatcher;
        var operation = SessionOperation;
        RdpTarget? Current() => dispatcher.Invoke(() => WebServer.MessagingRdpAccount(id) is { } account ? RdpTarget.From(account) : null);
        var target = Current();
        if (target == null || id == PrimarySessionRemote.AccountId || operation == null)
            throw new InvalidOperationException("只能对已授权的 RDP 会话执行此操作。");
        bool Allowed() => !ct.IsCancellationRequested && QuickActionPlan.IsAuthorized(grants) && Current() == target;
        if (!Allowed()) throw new InvalidOperationException("会话授权已变更。");
        var result = await operation(id,target.User,start,Allowed).ConfigureAwait(false);
        return result.msg;
    }

    public static async Task<byte[]> CaptureAsync(string id, Func<bool> grants, CancellationToken ct)
    {
        bool Allowed() => !ct.IsCancellationRequested && grants() && Application.Current.Dispatcher.Invoke(() =>
            !LanAgentHost.IsPaired(id) && WebServer.MessagingTargets().Any(t => t.Id == id));
        if (Application.Current.Dispatcher.Invoke(() => LanAgentHost.IsPaired(id)))
            throw new InvalidOperationException("目标在另一台电脑，局域网手动代理尚未提供会话截图。");
        if (!Allowed()) throw new InvalidOperationException("没有该会话的截图权限。");
        var session = Application.Current.Dispatcher.Invoke(() => id == PrimarySessionRemote.AccountId
            ? PrimarySessionRemote.GetTarget()?.SessionId : AccountStateCenter.Get(id)?.SessionId);
        if (session is not > 0) throw new InvalidOperationException("会话未上线。");
        return await RemoteDeviceTunnel.CaptureMessagingFrameAsync(id,session.Value,Allowed,ct).ConfigureAwait(false);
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

internal static partial class RemoteDeviceTunnel
{
    internal static async Task<byte[]> CaptureMessagingFrameAsync(string id,int session,Func<bool> allowed,CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var agent = WebServer.FindRemoteAgent(session);
        if (agent is not { } target || target.AccountId != id) throw new InvalidOperationException("会话采集代理未就绪。");
        var origin = new UriBuilder("http","127.0.0.1",target.Port).Uri;
        using var proof = AgentRequest(HttpMethod.Get,new Uri(origin,"/api/info"),target.Token,null);
        using var reply = await LocalAgent.SendAsync(proof,timeout.Token).ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();
        var info = JsonSerializer.Deserialize<AgentInfo>(await reply.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false),Json);
        if (info is not { Ok:true, RemoteControlEnabled:true } || info.Session != session || info.Account != id ||
            info.Pid != target.Pid || info.Port != target.Port || !allowed() || WebServer.FindRemoteAgent(session) != agent)
            throw new InvalidOperationException("无法核实当前会话的采集代理。");
        using var frame = AgentRequest(HttpMethod.Get,new Uri(origin,"/live"),target.Token,null);
        using var response = await LocalAgent.SendAsync(frame,HttpCompletionOption.ResponseHeadersRead,timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "image/jpeg") throw new InvalidDataException("没有可用的截图。");
        await response.Content.LoadIntoBufferAsync(8*1024*1024,timeout.Token).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        if (bytes.Length < 4 || !allowed() || WebServer.FindRemoteAgent(session) != agent)
            throw new InvalidOperationException("会话或截图权限已变更。");
        return bytes;
    }
}
