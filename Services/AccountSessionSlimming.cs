using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class AccountSessionSlimming
{
    private sealed record Login(int Id, long Started);
    private sealed record CompletedPass(Login Scope, string Detail);
    private sealed class Watch(Account account)
    {
        internal Account Account { get; } = account;
        internal ModuleMessaging.RdpTarget Target { get; } = ModuleMessaging.RdpTarget.From(account);
        internal string OwnerSid { get; } = account.SessionSlimOwnerSid!;
        internal CompletedPass? Applied { get; set; }
        internal bool Running { get; set; }
        internal string Detail { get; set; } = Waiting;
    }

    private const string Waiting = "等待此账号通过 RDP 登录并核验 Windows 会话。";
    private const string Component = "session-slim";
    private static readonly Dictionary<Account, Watch> Watches = new();
    private static readonly HashSet<Account> Saving = new();
    private static IDisposable? _tick;
    internal static event Action<Account>? Changed;

    internal static void Start()
    {
        _tick ??= TickHub.Register("SessionSlimmer.Accounts", 5, Refresh);
        Refresh();
    }

    internal static void Stop()
    {
        _tick?.Dispose();
        _tick = null;
        Watches.Clear();
    }

    internal static bool CanEnable(Account account, out string reason)
    {
        reason = !App.Config.Accounts.Contains(account) || !AccountScope.IsAllowed(account) ||
            !AccountScope.UsesLocalDelivery(account) || AccountScope.IsPrimaryUser(account) ||
            string.IsNullOrWhiteSpace(account.UserName)
                ? "仅支持在此电脑上通过 RDP 登录的已配置子账号。"
            : !App.Config.Settings.SessionSlimKillEnabled ? "请先在「会话瘦身」页开启进程清理总开关。"
            : !Environment.IsPrivilegedProcess ? "会话瘦身需要管理员权限。"
            : "";
        return reason.Length == 0;
    }

    internal static bool IsSaving(Account account) => Saving.Contains(account);

    internal static string Describe(Account account)
    {
        if (Saving.Contains(account)) return "正在保存会话瘦身设置…";
        if (!CanEnable(account, out var reason)) return reason;
        if (!account.SessionSlimEnabled)
            return "仅清理手机连接、跨设备和 Xbox 游戏栏的内置可选进程。开启时或下次 RDP 登录后执行。";
        return Watches.TryGetValue(account, out var watch) ? watch.Detail : Waiting;
    }

    internal static async Task<string?> SetEnabledAsync(Account account, bool enable)
    {
        var config = App.Config;
        if (!config.Accounts.Contains(account)) return "账号设置已变化。";
        if (enable && !CanEnable(account, out var reason)) return reason;
        if (!Saving.Add(account)) return null;

        string? previous = account.SessionSlimOwnerSid;
        var target = ModuleMessaging.RdpTarget.From(account);
        Watches.Remove(account);
        if (!enable) account.SessionSlimOwnerSid = null;
        Changed?.Invoke(account);
        try
        {
            if (enable)
            {
                string? sid = await Task.Run(() =>
                {
                    var owner = RdpSessionOperation.ResolveOwner(target.User);
                    using var self = WindowsIdentity.GetCurrent();
                    return owner != null && self.User is { } current && owner != current.Value &&
                        RdpSessionOperation.ResolveOwner(target.Login) == owner ? owner : null;
                });
                if (sid == null || !ReferenceEquals(config, App.Config) ||
                    target != ModuleMessaging.RdpTarget.From(account) || !CanEnable(account, out _))
                    return "无法核验所配置的 Windows 账号及其 RDP 登录身份。";
                account.SessionSlimOwnerSid = sid;
            }
            await ConfigStore.SaveConfirmedAsync(config);
        }
        catch (Exception ex)
        {
            if (enable) account.SessionSlimOwnerSid = previous;
            ApplicationLog.Write(Component, $"无法保存账号设置 · {ex.GetType().Name}", account.UserName);
            return enable ? "无法保存会话瘦身设置。" : "本次运行已停止会话瘦身，关闭设置尚未保存。";
        }
        finally
        {
            Saving.Remove(account);
            Refresh();
            Changed?.Invoke(account);
        }
        return null;
    }

    private static bool Allowed(Account account) =>
        account.SessionSlimEnabled && !Saving.Contains(account) && CanEnable(account, out _);

    internal static void Refresh()
    {
        if (_tick == null) return;
        foreach (var (account, watch) in Watches.ToArray())
        {
            if (Allowed(account) && watch.OwnerSid == account.SessionSlimOwnerSid &&
                watch.Target == ModuleMessaging.RdpTarget.From(account)) continue;
            Watches.Remove(account);
            Changed?.Invoke(account);
        }
        if (!App.Config.Settings.SessionSlimKillEnabled) return;
        foreach (var account in App.Config.Accounts.ToArray())
        {
            if (!Allowed(account)) continue;
            if (!Watches.TryGetValue(account, out var watch))
            {
                Watches.Add(account, watch = new(account));
                Changed?.Invoke(account);
            }
            if (!watch.Running)
            {
                watch.Running = true;
                _ = ObserveAsync(watch);
            }
        }
    }

    private static bool Current(Watch watch) => _tick != null && Watches.TryGetValue(watch.Account, out var registered) &&
        ReferenceEquals(registered, watch) && Allowed(watch.Account) &&
        watch.OwnerSid == watch.Account.SessionSlimOwnerSid &&
        watch.Target == ModuleMessaging.RdpTarget.From(watch.Account);

    private static async Task ObserveAsync(Watch watch)
    {
        var dispatcher = Application.Current.Dispatcher;
        var target = watch.Target;
        var applied = watch.Applied;
        bool Granted() => !dispatcher.HasShutdownStarted && dispatcher.Invoke(() => Current(watch), DispatcherPriority.Send);
        try
        {
            var update = await Task.Run(() =>
            {
                if (applied is { } complete &&
                    WtsSessionQuery.ReadIdentity(complete.Scope.Id, requireActualDisconnectedState: true) is { State: "Active" } current &&
                    current.LogonTime == complete.Scope.Started)
                    return (Detail: complete.Detail, Applied: applied);

                var (login, error) = RdpSessionOperation.FindLocal(target.User, target.Login, target.SessionId);
                if (login is not { State: "Active" } || !SessionSlimmer.IsCurrentSlimLogin(login))
                    return (Detail: error ?? Waiting, Applied: applied);
                if (login.OwnerSid != watch.OwnerSid)
                    return (Detail: "Windows 账号身份已变化。请关闭会话瘦身并为此账号重新开启。", Applied: applied);
                var scope = new Login(login.Id, login.LogonTime);
                if (scope == applied?.Scope) return (Detail: applied!.Detail, Applied: applied);
                if (DateTime.UtcNow.ToFileTimeUtc() - login.LogonTime < TimeSpan.FromSeconds(8).Ticks)
                    return (Detail: $"会话 {login.Id} · 等待本次 RDP 登录完成启动。", Applied: applied);
                if (!Granted()) return (Detail: (string?)null, Applied: applied);

                var result = SessionSlimmer.SlimVerifiedLogin(login, target.User, Granted);
                string detail = $"会话 {login.Id} · {result.Message}";
                ApplicationLog.Write(Component, detail +
                    (result.Names.Count == 0 ? "" : " " + string.Join("、", result.Names)), target.User);
                return (Detail: detail, Applied: new CompletedPass(scope, detail));
            });
            if (!Current(watch)) return;
            watch.Applied = update.Applied;
            if (update.Detail is { } detail && watch.Detail != detail)
            {
                watch.Detail = detail;
                Changed?.Invoke(watch.Account);
            }
        }
        catch (Exception ex)
        {
            if (!Current(watch)) return;
            const string failed = "未能核验或处理此账号的 RDP 会话。";
            if (watch.Detail != failed)
            {
                watch.Detail = failed;
                ApplicationLog.Write(Component, $"{failed} · {ex.GetType().Name}", target.User);
                Changed?.Invoke(watch.Account);
            }
        }
        finally { watch.Running = false; }
    }
}
