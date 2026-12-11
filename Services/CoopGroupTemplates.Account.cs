using System;
using System.ComponentModel;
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
        var target = BgiEditorRuntime.Resolve(account.UserName);
        string root = Path.GetDirectoryName(target.Exe)!;
        string groupIdentity = ReadGroupIdentity(target.Exe);
        var gate = CoopRideLaunch.InstallationGate(target.Exe);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            bool SameAccount() => ReferenceEquals(cfg, App.Config) &&
                AccountScope.Accounts(cfg).Any(candidate => ReferenceEquals(candidate, account) && AccountScope.UsesLocalDelivery(candidate)) &&
                BgiEditorRuntime.Resolve(account.UserName) == target && BgiEditorRuntime.Equal(ReadGroupIdentity(target.Exe), groupIdentity) &&
                HasSeparateGroups(cfg, account.UserName, groupIdentity);
            if (!SameAccount()) throw BgiEditorRuntime.Unknown();
            using var lease = target.Lock();
            var prepared = Build(root, templates);
            if (prepared.All(group => group.Content == null)) return prepared.Select(group => group.Path).ToArray();

            using var previous = target.Inspect();
            var ownsLogin = previous == null ? null : FlowRunner.BindLocalSession(accountId, target.SessionId, cfg,
                SameAccount, out _);
            if (previous != null && ownsLogin?.Invoke() != true) throw BgiEditorRuntime.Unknown();
            bool restart = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                if (previous != null)
                {
                    using var current = target.Inspect();
                    if (current?.Id != previous.Id || ownsLogin?.Invoke() != true) throw BgiEditorRuntime.Unknown();
                    previous.Kill(entireProcessTree: false);
                    restart = true;
                    await previous.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                }

                void RequireClosed()
                {
                    ct.ThrowIfCancellationRequested();
                    if (!SameAccount() || ownsLogin?.Invoke() == false) throw BgiEditorRuntime.Unknown();
                    using var live = target.Inspect();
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
                using var running = target.Inspect();
                if (running != null) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var restored = await SystemLauncher.LaunchQuickActionAsync(target.SessionId, target.OwnerSid, false,
                    target.Exe, "", root, timeout.Token, owns).ConfigureAwait(false);
                var deadline = DateTime.UtcNow.AddSeconds(10);
                do
                {
                    using var process = target.Inspect();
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

    private static bool HasSeparateGroups(AppConfig cfg, string user, string groupIdentity)
    {
        var bound = cfg.Settings.BgiPaths.Where(path => !BgiEditorRuntime.Equal(path.Key, user)).Select(path => path.Value);
        var discovered = cfg.Accounts.Where(other => AccountScope.UsesLocalDelivery(other) &&
            !BgiEditorRuntime.Equal(other.UserName, user)).Select(other => BgiPathResolver.GetPath(other.UserName));
        foreach (string path in bound.Concat(discovered).Select(BgiPathResolver.Normalize).Distinct(StringComparer.OrdinalIgnoreCase))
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
