using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal sealed class EditorFault(int status, string message) : Exception(message)
{
    internal int Status => status;
}

internal static class BgiEditorRuntime
{
    internal static bool Equal(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    internal static EditorFault Unknown() => new(503, "无法确认账号、会话、路径或进程归属，请刷新后重试");

    internal static (string[] Dragons, string[] Groups) ReadUpdateTaskChoices(string user, string path,
        CancellationToken token = default)
    {
        var target = Resolve(user);
        if (!Equal(target.Exe, path)) throw Unknown();
        var data = BgiDataCenter.ReadFiles(target.User, target.Exe);
        return (data.OneDragonConfigs.Where(name => ValidName(name, true)).ToArray(),
            data.ScriptGroups.Where(name => ValidName(name, false)).ToArray());

        bool ValidName(string name, bool oneDragon)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var stream = target.OpenNamedUpdateTask(oneDragon, name);
                return true;
            }
            catch (Exception ex) when (ex is EditorFault or IOException or UnauthorizedAccessException or JsonException)
            {
                return false;
            }
        }
    }

    internal static Target Resolve(string user)
    {
        if (string.IsNullOrWhiteSpace(user) || user != user.Trim() || user.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new EditorFault(400, "须提供有效账号");
        var cfg = App.Config;
        var accounts = AccountScope.Accounts(cfg).Where(a => AccountScope.UsesLocalDelivery(a) && Equal(a.UserName, user)).ToArray();
        if (accounts.Length != 1) throw new EditorFault(404, "账号未配置或不在管理范围内");
        var bindings = cfg.Settings.BgiPaths.ToArray();
        var match = bindings.Where(p => Equal(p.Key, user)).ToArray();
        if (match.Length != 1)
            throw new EditorFault(503, "此账号没有唯一的 BetterGI 路径绑定，请在数据中心确认。");
        if (!Path.IsPathFullyQualified(match[0].Value))
            throw new EditorFault(503, "此账号绑定的 BetterGI 路径不是完整的本机路径。");
        string exe = Path.GetFullPath(match[0].Value);
        if (BgiPathResolver.FindConflictingUpdateBinding(user, exe) is { } conflict)
            throw new EditorFault(409, SharedDirectoryMessage(conflict));
        return ResolveLocalTarget(accounts[0].UserName, exe);
    }

    internal static string SharedDirectoryMessage(string other)
        => $"账号「{other}」也绑定了此 BetterGI 安装目录。请为所选账号绑定独立目录。若旧绑定已无用，请在可管理「{other}」的实例中打开 BetterGI 更新页，添加该账号并点「改」清空旧路径。";

    internal static Target ResolveLocalTarget(string user, string exe)
    {
        if (!Path.IsPathFullyQualified(exe) || exe.StartsWith(@"\\", StringComparison.Ordinal))
            throw new EditorFault(503, "BetterGI 路径必须指向本机磁盘上的完整文件路径。");
        if (!Equal(Path.GetFileName(exe), "BetterGI.exe"))
            throw new EditorFault(503, "选择的路径没有指向 BetterGI.exe。");
        if (!File.Exists(exe))
            throw new EditorFault(503, "在所选目录找不到 BetterGI.exe，或当前账号无法读取该文件。");
        CheckLocalPath(exe);
        var sessions = (WtsSessionQuery.Enumerate(includeDomain: true)
            ?? throw new EditorFault(503, "Windows 无法读取本机登录会话列表。")).Where(s => Equal(s.UserName, user)).ToArray();
        if (sessions.Length > 1)
            throw new EditorFault(409, "此 Windows 用户有多个同名登录会话，无法选定更新目标。");
        if (sessions.Length == 1 && !Equal(sessions[0].Domain, Environment.MachineName))
            throw new EditorFault(409, "找到的是其他计算机或域的同名登录，无法核对为本机账号。");
        SecurityIdentifier sid;
        try { sid = (SecurityIdentifier)new NTAccount(Environment.MachineName, user).Translate(typeof(SecurityIdentifier)); }
        catch (IdentityNotMappedException) { throw new EditorFault(503, "Windows 无法解析此本机账号的身份，请核对用户名。"); }
        return new Target(user, exe, sessions.Length == 0 ? -1 : sessions[0].Id, sid.Value);
    }

    internal static void CheckLocalPath(string path)
    {
        for (string? item = path; item != null; item = Path.GetDirectoryName(item))
            if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != 0)
                throw new EditorFault(503, "BetterGI 路径包含符号链接或目录联接，请使用实际文件路径。");
    }

    internal sealed record Target(string User, string Exe, int SessionId, string OwnerSid)
    {
        private string UserDir => Path.Combine(Path.GetDirectoryName(Exe)!, "User");
        internal void RequireUnchanged()
        {
            if (Resolve(User) != this) throw Unknown();
        }

        // Hold a kernel handle through the action. Windows cannot recycle the PID until it closes.
        internal Process? Inspect()
        {
            var processes = Process.GetProcessesByName("BetterGI");
            Process? found = null;
            try
            {
                foreach (var p in processes)
                {
                    if (!BgiProcessProbe.TryRead(p, handle =>
                    {
                        var owner = BrokerSecurity.InspectProcess(p.Id);
                        bool pathMatches = Equal(Path.GetFullPath(BgiProcessProbe.ReadImage(handle)), Exe);
                        bool matches = owner.SessionId == SessionId && owner.Sid == OwnerSid && pathMatches;
                        if (matches) _ = p.SafeHandle;
                        return (owner, pathMatches, matches);
                    }, out var evidence)) continue;
                    if (evidence.owner.SessionId != SessionId && evidence.owner.Sid != OwnerSid && !evidence.pathMatches) continue;
                    if (!evidence.matches || found != null && !BgiProcessProbe.HasExited(found)) throw Unknown();
                    found = p;
                }
                if (found != null && BgiProcessProbe.HasExited(found))
                    found = null;
                return found;
            }
            catch { found = null; throw; }
            finally { foreach (var p in processes) if (p != found) p.Dispose(); }
        }

        internal FileStream Lock()
        {
            string path = Path.Combine(UserDir, ".soullink-editor.lock");
            CheckLocalPath(UserDir);
            if (File.Exists(path)) CheckLocalPath(path);
            try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { throw new EditorFault(409, "账号正忙或无法取得编辑锁"); }
        }

        internal FileStream OpenDragon(string name)
        {
            if (!SafeName(name)) throw new EditorFault(400, "一条龙名称无效");
            string path = Path.Combine(UserDir, "OneDragon", name + ".json");
            if (!File.Exists(path)) throw new EditorFault(404, "该账号没有此一条龙配置");
            CheckLocalPath(path);
            return File.OpenRead(path);
        }

        internal FileStream OpenNamedUpdateTask(bool oneDragon, string name)
        {
            if (!SafeName(name)) throw new EditorFault(400, "任务名称无效");
            string folder = oneDragon ? "OneDragon" : "ScriptGroup";
            string path = Path.Combine(UserDir, folder, name + ".json");
            if (!File.Exists(path)) throw new EditorFault(404, "更新后找不到同名任务");
            CheckLocalPath(path);

            var config = File.OpenRead(path);
            try
            {
                using var json = JsonDocument.Parse(config, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                });
                if (json.RootElement.ValueKind != JsonValueKind.Object)
                    throw new EditorFault(409, "更新后的任务配置无效");
                var names = json.RootElement.EnumerateObject()
                    .Where(field => field.Name.Equals("name", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (names.Length != 1 || names[0].Value.ValueKind != JsonValueKind.String
                    || names[0].Value.GetString() != name)
                    throw new EditorFault(409, "更新后的任务配置名称与原任务不一致");
                return config;
            }
            catch
            {
                config.Dispose();
                throw;
            }
        }

        internal async Task Stop(Process target)
        {
            CheckLocalPath(Path.Combine(UserDir, "config.json"));
            var data = BgiDataCenter.ReadFiles(User, Exe);
            string key = data.CancelTaskHotkey;
            if (data.Error.Length != 0 || HotkeySpec.Parse(key) is not { IsMouse: false, Key: > 0 })
                throw new EditorFault(409, "无法读取有效的停止当前脚本快捷键");
            string path = BgiLogWatcher.FindTodayLog(Exe);
            if (!File.Exists(path)) throw new EditorFault(409, "缺少今日日志，无法确认停止快捷键");
            CheckLocalPath(path);
            using var log = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long offset = log.Seek(0, SeekOrigin.End);
            RequireExact(target);
            var baseline = DateTime.Now;
            var sent = await BgiTaskPreparer.SendStopHotkeyAsync(SessionId, target.Id, key, default);
            if (!sent.Sent) throw new EditorFault(409, "停止快捷键投递失败");
            var timer = Stopwatch.StartNew();
            while (!target.HasExited && timer.Elapsed < TimeSpan.FromSeconds(10))
            {
                long count = log.Length - offset;
                if (count is < 0 or > 262144) throw Unknown();
                if (count > 0)
                {
                    log.Position = offset;
                    byte[] bytes = new byte[(int)count];
                    await log.ReadExactlyAsync(bytes);
                    string text = Encoding.UTF8.GetString(bytes);
                    if (BgiTaskPreparer.HasHotkeyPressEvidence(text, baseline, key) || BgiTaskPreparer.HasScriptStopEvidence(text, baseline))
                    {
                        RequireExact(target);
                        target.Kill(entireProcessTree: false);
                        await target.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                        break;
                    }
                }
                await Task.Delay(250);
            }
            if (!target.HasExited) throw new EditorFault(409, "未收到停止快捷键确认，已保留 BGI 进程");
            RequireUnchanged();
            using var remaining = Inspect();
            if (remaining != null) throw Unknown();
        }

        private void RequireExact(Process held)
        {
            RequireUnchanged();
            using var current = Inspect();
            if (held.HasExited || current?.Id != held.Id) throw Unknown();
        }
    }

    internal static bool SafeName(string name) => name.Length is > 0 and <= 128 && name == name.Trim()
        && name[0] != '-' && !name.EndsWith('.') && name is not ("." or "..")
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !name.Any(char.IsControl);
}
