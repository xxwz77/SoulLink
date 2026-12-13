using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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

    private static bool IsEligible(Account account) => !string.IsNullOrWhiteSpace(account.Id) &&
        !string.IsNullOrWhiteSpace(account.UserName) && AccountScope.IsAllowed(account) &&
        AccountScope.UsesLocalDelivery(account) && !AccountScope.IsPrimaryUser(account) &&
        account.Id != PrimarySessionRemote.AccountId && RdpSessionOperation.ResolveOwner(account.UserName) is { } sid &&
        sid == RdpSessionOperation.ResolveOwner(account.EffectiveRdpUserName);

    private static string Revision(Account account) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        Target = ModuleMessaging.RdpTarget.From(account),
        Owner = RdpSessionOperation.ResolveOwner(account.UserName),
        account.RdpBackend,
        account.RdpAutoDisconnect,
        Credential = account.PasswordCipher, // Already protected. This opaque revision stays on this machine.
    })));

    public async Task<DesktopLocalSessionTarget[]> GetTargetsAsync(CancellationToken ct) =>
        await Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (!moduleActive()) return Array.Empty<DesktopLocalSessionTarget>();
            return AccountScope.Accounts().Where(a => a != null && !string.IsNullOrWhiteSpace(a.Id))
                .GroupBy(a => a.Id, StringComparer.Ordinal).Where(group => group.Count() == 1)
                .Select(group => group.First()).Where(IsEligible)
                .Select(a => new DesktopLocalSessionTarget(a.Id, a.Caption, Revision(a))).ToArray();
        }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);

    public async Task<DesktopLocalSessionResult> ConnectAsync(string accountId, string revision, Func<bool> authorized, CancellationToken ct)
    {
        bool dispatched = false;
        try
        {
            return await Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                bool Active() => !ct.IsCancellationRequested && moduleActive() && RdpSessionOperation.IsAuthorized(authorized);
                if (!Active()) return Refuse("小号启动插件未启用，或本机启动授权已改变。");
                var candidates = AccountScope.Accounts().Where(a => a.Id == accountId).Take(2).ToArray();
                if (candidates is not [var account] || !IsEligible(account) || !string.Equals(Revision(account), revision, StringComparison.Ordinal))
                    return Refuse("本机账号或连接配置已变更，请重新选择。");
                if (Application.Current.MainWindow is not MainWindow window)
                    return Refuse("SoulLink 桌面宿主尚未就绪。");

                var (login, problem) = RdpSessionOperation.FindCommandTarget(account.UserName, account.EffectiveRdpUserName, account.SessionId);
                if (problem != null) return Refuse(problem);
                if (login?.Id == SessionService.CurrentSessionId) return Refuse("不能连接运行 SoulLink 的会话。");
                if (login is { State: "Active" })
                    return new DesktopLocalSessionResult(DesktopLocalSessionOutcome.Connected, "目标 Windows 用户已经登录，未重复连接。");

                bool Allowed() => Active() && ReferenceEquals(Application.Current.MainWindow, window) &&
                    App.Config.Accounts.Contains(account) && IsEligible(account) && string.Equals(Revision(account), revision, StringComparison.Ordinal);
                if (!Allowed()) return Refuse("本机启动授权已改变。");
                dispatched = true;
                var (ok, message) = await window.ConsoleView.RunRdpCommandAsync(account, RdpCommandOperation.Connect, Allowed);
                return new DesktopLocalSessionResult(ok && Allowed() ? DesktopLocalSessionOutcome.Connected : DesktopLocalSessionOutcome.Unknown, message);
            }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task.Unwrap().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new DesktopLocalSessionResult(dispatched ? DesktopLocalSessionOutcome.Unknown : DesktopLocalSessionOutcome.NotStarted,
                dispatched ? "连接结果待核对；不会重复发起。" : "本机启动在执行前已取消。");
        }
    }

    private static DesktopLocalSessionResult Refuse(string message) => new(DesktopLocalSessionOutcome.NotStarted, message);
}
