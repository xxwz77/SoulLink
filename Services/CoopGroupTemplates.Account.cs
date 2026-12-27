using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.Relay;

namespace SoulLink.Services;

internal static partial class CoopGroupTemplates
{
    internal static Task<string[]> GenerateForAccountAsync(string accountId, CancellationToken ct)
        => GenerateForAccountAsync(accountId, TemplateSet.All, ct);

    internal static async Task<string[]> GenerateForAccountAsync(string accountId, TemplateSet templates, CancellationToken ct)
    {
        // Path resolution, process inspection and template validation all read disk or WTS.
        try { return await Task.Run(() => GenerateForAccountCoreAsync(accountId, templates, ct), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is EditorFault or Win32Exception)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }
    }

    private static async Task<string[]> GenerateForAccountCoreAsync(string accountId, TemplateSet templates, CancellationToken ct)
    {
        var cfg = App.Config;
        var account = AccountScope.Accounts(cfg).SingleOrDefault(a => a.Id == accountId && AccountScope.UsesLocalDelivery(a))
            ?? throw new InvalidOperationException("须选择一个可管理的本机 Windows 账号。");
        var target = TemplateTarget(account);
        string root = Path.GetDirectoryName(target.Exe)!;
        string groupIdentity = ReadGroupIdentity(target.Exe);
        var gate = CoopRideLaunch.InstallationGate(target.Exe);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool SameAccount() => CheckTarget(refresh: false);
            bool CheckTarget(bool refresh) => ReferenceEquals(cfg, App.Config) &&
                AccountScope.Accounts(cfg).Any(candidate => ReferenceEquals(candidate, account) && AccountScope.UsesLocalDelivery(candidate)) &&
                TemplateTarget(account) == target && BgiEditorRuntime.Equal(ReadGroupIdentity(target.Exe), groupIdentity) &&
                HasSeparateGroups(cfg, account, target, groupIdentity, refresh);
            if (!CheckTarget(refresh: true)) throw BgiEditorRuntime.Unknown();
            using var lease = target.Lock();
            var prepared = Build(root, templates);
            if (prepared.All(group => group.Content == null)) return prepared.Select(group => group.Path).ToArray();

            using var previous = InspectTemplate(target);
            var ownsLogin = previous == null ? null : FlowRunner.BindLocalSession(accountId, target.SessionId, cfg,
                SameAccount, out _);
            if (previous != null && ownsLogin?.Invoke() != true) throw BgiEditorRuntime.Unknown();
            bool restart = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (previous != null)
                {
                    using var current = InspectTemplate(target);
                    if (current?.Id != previous.Id || ownsLogin?.Invoke() != true) throw BgiEditorRuntime.Unknown();
                    previous.Kill(entireProcessTree: false);
                    restart = true;
                    await previous.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                }

                void RequireClosed()
                {
                    ct.ThrowIfCancellationRequested();
                    if (!CheckTarget(refresh: true) || ownsLogin?.Invoke() == false) throw BgiEditorRuntime.Unknown();
                    using var live = InspectTemplate(target);
                    if (live != null) throw new InvalidOperationException("BetterGI 已重新启动，未继续写入配置组。");
                }

                RequireClosed();
                prepared = Build(root, templates);
                var paths = Write(prepared, RequireClosed);
                ApplicationLog.Write("app", $"feature=coop_group_templates session={target.SessionId} scope={templates} result=saved groups={paths.Length}");
                return paths;
            }
            finally
            {
                if (restart && ownsLogin != null)
                    await RestoreAsync(ownsLogin).ConfigureAwait(false);
            }

            async Task RestoreAsync(Func<bool> owns)
            {
                if (!owns()) throw new InvalidOperationException("原 BetterGI 已退出，但登录会话发生变化，无法自动恢复。");
                using var running = InspectTemplate(target);
                if (running != null) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var restored = await SystemLauncher.LaunchQuickActionAsync(target.SessionId, target.OwnerSid, false,
                    target.Exe, "", root, timeout.Token, owns).ConfigureAwait(false);
                var deadline = DateTime.UtcNow.AddSeconds(10);
                do
                {
                    using var process = InspectTemplate(target);
                    if (process != null)
                    {
                        ApplicationLog.Write("app", $"feature=coop_group_templates session={target.SessionId} result=restored");
                        return;
                    }
                    await Task.Delay(250).ConfigureAwait(false);
                } while (restored.Ok && owns() && DateTime.UtcNow < deadline);
                ApplicationLog.Write("app", $"feature=coop_group_templates session={target.SessionId} result=restore_failed");
                throw new InvalidOperationException("原 BetterGI 已退出，但无法确认该账号的 BetterGI 已恢复，请核对目标会话。");
            }
        }
        finally { gate.Release(); }
    }

    // The independent client manages only its own Windows login. Keep the
    // desktop editor's checks for explicitly saved, even removed, accounts.
    private static BgiEditorRuntime.Target TemplateTarget(Account account)
    {
        if (!App.IsCoopClient) return BgiEditorRuntime.Resolve(account.UserName);
        int session = SessionService.CurrentSessionId;
        string user = account.UserName;
        string exe = BgiPathResolver.GetBoundPath(user);
        if (session <= 0 || App.Config.Accounts.Count != 1 ||
            !BgiEditorRuntime.Equal(SessionService.BareName(user), SessionService.BareName(SessionService.CurrentUser)) ||
            SessionExplorer.InspectLoggedOn(session) is not { } login ||
            login.OwnerSid != RdpSessionOperation.ResolveOwner(user) ||
            !BgiEditorRuntime.Equal(BgiInstallation.Resolve(exe), exe)) throw BgiEditorRuntime.Unknown();
        BgiEditorRuntime.CheckLocalPath(exe);
        return new(user, exe, session, login.OwnerSid);
    }

    private static Process? InspectTemplate(BgiEditorRuntime.Target target)
    {
        if (!App.IsCoopClient) return target.Inspect();
        if (target.SessionId <= 0 || target.SessionId != SessionService.CurrentSessionId)
            throw BgiEditorRuntime.Unknown();
        var processes = Process.GetProcessesByName("BetterGI");
        Process? found = null;
        try
        {
            foreach (var process in processes)
            {
                // Never open another login's image or token.
                if (process.SessionId != target.SessionId) continue;
                if (!BgiProcessProbe.TryRead(process, handle =>
                {
                    var owner = BrokerSecurity.InspectProcess(process.Id);
                    if (owner.SessionId != target.SessionId || owner.Sid != target.OwnerSid ||
                        !BgiEditorRuntime.Equal(Path.GetFullPath(BgiProcessProbe.ReadImage(handle)), target.Exe))
                        return false;
                    _ = process.SafeHandle;
                    return true;
                }, out bool matches)) continue;
                if (!matches || found != null && !BgiProcessProbe.HasExited(found)) throw BgiEditorRuntime.Unknown();
                found = process;
            }
            if (found != null && BgiProcessProbe.HasExited(found)) found = null;
            return found;
        }
        catch { found = null; throw; }
        finally { foreach (var process in processes) if (process != found) process.Dispose(); }
    }

    private static bool HasSeparateGroups(AppConfig cfg, Account account, BgiEditorRuntime.Target target,
        string groupIdentity, bool refresh)
    {
        // Keep checking the physical identity of every saved binding, including hidden or removed users.
        // A discovered path alone is not proof that another account owns this installation.
        if (BgiPathResolver.FindTaskDirectoryConflict(cfg, account.Id, target.Exe, writableData: true,
                refresh: refresh, sessionId: target.SessionId) != null) return false;
        if (App.IsCoopClient) return true;
        var bound = cfg.Settings.BgiPaths.Where(path => !BgiEditorRuntime.Equal(path.Key, account.UserName)).Select(path => path.Value);
        foreach (string path in bound.Select(BgiPathResolver.Normalize).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Path.IsPathFullyQualified(path) || !Directory.Exists(Path.Combine(Path.GetDirectoryName(path)!, "User", "ScriptGroup"))) continue;
            if (BgiEditorRuntime.Equal(ReadGroupIdentity(path), groupIdentity)) return false;
        }
        return true;
    }

    private static string ReadGroupIdentity(string exe)
    {
        string path = Path.Combine(Path.GetDirectoryName(exe)!, "User", "ScriptGroup");
        var result = SessionExplorer.CheckDocument(new(path, null), static (_, _) => false);
        return result is { Ok: true, Identity: { Length: > 0 } id } ? id :
            throw new InvalidOperationException("无法确认 BetterGI 配置组指向独立的本机目录。");
    }
}
