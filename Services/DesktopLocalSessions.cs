using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Models;
using SoulLink.Plugins;
using SoulLink.Views;

namespace SoulLink.Services;

/// <summary>Only issued to the verified module; target identity is always rechecked by the desktop host.</summary>
internal sealed class DesktopLocalSessions(Func<bool> moduleActive) : IDesktopLocalSessions
{
    internal const string HolderModuleId = "nexus-bgi-holder";
    public string ModuleDataDirectory => Path.Combine(AppIdentity.DataDir, "ModuleData", HolderModuleId);

    private static DesktopLocalSessionTarget? Describe(Account account)
    {
        if (string.IsNullOrWhiteSpace(account.Id) || account.Id == PrimarySessionRemote.AccountId ||
            string.IsNullOrWhiteSpace(account.UserName) || !AccountScope.IsAllowed(account) ||
            !AccountScope.UsesLocalDelivery(account) || AccountScope.IsPrimaryUser(account))
            return null;

        // Resolve the local SAM name independently. A domain alias or a login
        // override must not redirect a saved binding to a different principal.
        var owner = RdpSessionOperation.ResolveOwner(account.UserName);
        if (owner == null || owner != RdpSessionOperation.ResolveOwner(account.EffectiveRdpUserName) ||
            owner != RdpSessionOperation.ResolveOwner(Environment.MachineName + "\\" + SessionService.BareName(account.UserName)))
            return null;
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not { } current || owner == current.Value) return null;

        // Only the digest crosses the contract. It must survive a desktop restart.
        var revision = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Target = ModuleMessaging.RdpTarget.From(account),
            owner, account.RdpBackend, account.RdpAutoDisconnect, account.PasswordCipher,
            account.RdpCertificateFingerprint, account.RdpRedirectDrives, account.RdpRedirectClipboard,
            account.RdpRedirectSmartCards, account.RdpRedirectPrinters, account.RdpRedirectPorts,
        }));
        string label = account.Caption == account.UserName ? account.UserName : $"{account.Caption} ({account.UserName})";
        return new(account.Id, label, Convert.ToHexString(revision));
    }

    private static Account? UniqueAccount(string id) =>
        App.Config.Accounts.Where(a => a?.Id == id).Take(2).ToArray() is [var account] ? account : null;

    public async Task<DesktopLocalSessionTarget[]> GetTargetsAsync(CancellationToken ct) =>
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (!moduleActive() || RdpSessionOperation.IsDesktopExiting) return Array.Empty<DesktopLocalSessionTarget>();
            return App.Config.Accounts.Where(a => a != null && !string.IsNullOrWhiteSpace(a.Id))
                .GroupBy(a => a.Id, StringComparer.Ordinal).Where(group => group.Count() == 1)
                .Select(group => Describe(group.First())).OfType<DesktopLocalSessionTarget>().ToArray();
        }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);

    public async Task<DesktopLocalSessionResult> ConnectAsync(string accountId, string revision, Func<bool> authorized, CancellationToken ct)
    {
        if (Application.Current is not { } app || app.Dispatcher.HasShutdownStarted)
            return Refuse("SoulLink 桌面宿主尚未就绪。");
        bool dispatched = false;
        try
        {
            return await app.Dispatcher.InvokeAsync(async () =>
            {
                bool Active() => authorized != null && !ct.IsCancellationRequested && moduleActive() &&
                    RdpSessionOperation.IsAuthorized(authorized);
                if (!Active()) return Refuse("小号启动插件未启用，或本机启动授权已改变。");
                if (string.IsNullOrEmpty(revision) || UniqueAccount(accountId) is not { } account ||
                    Describe(account)?.Revision != revision)
                    return Refuse("本机账号或连接配置已变更，请重新选择。");
                if (app.MainWindow is not MainWindow window)
                    return Refuse("SoulLink 桌面宿主尚未就绪。");

                var (login, problem) = RdpSessionOperation.FindCommandTarget(account.UserName, account.EffectiveRdpUserName, account.SessionId);
                if (problem != null) return Refuse(problem);
                if (login?.Id == SessionService.CurrentSessionId) return Refuse("不能连接运行 SoulLink 的会话。");
                bool Allowed() => Active() && ReferenceEquals(app.MainWindow, window) &&
                    ReferenceEquals(UniqueAccount(accountId), account) && Describe(account)?.Revision == revision;
                if (!Allowed()) return Refuse("本机启动授权已改变。");
                if (login is { State: "Active" })
                    return new DesktopLocalSessionResult(DesktopLocalSessionOutcome.Connected, "目标 Windows 用户已经登录，未重复连接。");

                dispatched = true;
                var (ok, message) = await window.ConsoleView.RunRdpCommandAsync(account, RdpCommandOperation.Connect, Allowed);
                return ok && Allowed()
                    ? new DesktopLocalSessionResult(DesktopLocalSessionOutcome.Connected, message)
                    : new DesktopLocalSessionResult(DesktopLocalSessionOutcome.Unknown, "连接结果待核对，请先检查目标桌面。");
            }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task.Unwrap().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new DesktopLocalSessionResult(dispatched ? DesktopLocalSessionOutcome.Unknown : DesktopLocalSessionOutcome.NotStarted,
                dispatched ? "连接结果待核对；不会重复发起。" : "本机启动未执行，请检查授权和桌面状态。");
        }
    }

    private static DesktopLocalSessionResult Refuse(string message) => new(DesktopLocalSessionOutcome.NotStarted, message);
}
