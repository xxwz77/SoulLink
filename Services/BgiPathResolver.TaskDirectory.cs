using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

public static partial class BgiPathResolver
{
    // The standalone settings page pins the caller's installation. Its
    // launch path must not fall back to cross-session process discovery.
    internal static string GetTaskPath(string userName) =>
        App.IsCoopClient ? GetBoundPath(userName) : GetPath(userName);

    private static readonly object TaskInstanceGate = new();
    private static long _taskInstancesUntil;
    private static BgiLogWatcher.Instance[] _taskInstances = [];

    // Discover() drops additional instances of the same account. Only refresh
    // all processes at a task boundary, not on every launch authorization poll.
    private static BgiLogWatcher.Instance[] TaskInstances(bool refresh)
    {
        lock (TaskInstanceGate)
        {
            if (refresh || Environment.TickCount64 >= _taskInstancesUntil)
            {
                _taskInstances = BgiLogWatcher.DiscoverAll().ToArray();
                _taskInstancesUntil = Environment.TickCount64 + 1000;
            }
            return _taskInstances;
        }
    }

    // GetPath may return a remembered path even after ClearBinding. Only actual
    // local bindings and running sessions are evidence of a second writer.
    internal static string? FindTaskDirectoryConflict(AppConfig cfg, string accountId, string exe,
        bool writableData = false, bool refresh = false, int sessionId = 0) =>
        ScanTaskDirectories(cfg, accountId, exe, writableData, refresh, sessionId, out _);

    // A scheduled login can start before AccountStateCenter knows the caller's
    // session. Only an actual directory collision needs one fresh WTS lookup.
    // This identifies a possible self-match, never grants access to a session.
    internal static async Task<string?> CheckInitialTaskDirectoryAsync(AppConfig cfg, Account account,
        string exe, bool writableData, int sessionId)
    {
        string id = account.Id, user = account.UserName;
        string? error = ScanTaskDirectories(cfg, id, exe, writableData, true, sessionId, out int candidate);
        if (candidate <= 0 || error == null) return error;
        const string uncertain = "无法确认正在使用该 BetterGI 目录的 Windows 会话，请核对后重试。";
        try
        {
            var sessions = await SessionService.QueryAsync().ConfigureAwait(false);
            if (cfg != App.Config || account.Id != id || account.UserName != user || !cfg.Accounts.Contains(account))
                return uncertain;
            string bare = SessionService.BareName(user);
            var sameUser = sessions.Where(s => s.Id > 0 && string.Equals(SessionService.BareName(s.UserName),
                bare, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            if (bare.Length == 0 || sameUser.Count != 1 || sessions.Count(s => s.Id == candidate) != 1)
                return uncertain;
            return SessionService.Find(sameUser, user)?.Id == candidate ? null : error;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return uncertain; }
    }

    private static string? ScanTaskDirectories(AppConfig cfg, string accountId, string exe,
        bool writableData, bool refresh, int sessionId, out int candidate)
    {
        candidate = 0;
        const string unknown = "无法核实 BetterGI 的实际目录，请检查本机路径和访问权限。";
        try
        {
            var target = cfg.Accounts.SingleOrDefault(a => a.Id == accountId);
            if (target == null || !AccountScope.UsesLocalDelivery(target) || cfg != App.Config) return unknown;
            string physical = BgiInstallation.Resolve(exe);
            if (App.IsCoopClient)
            {
                int local = SessionService.CurrentSessionId;
                if (cfg.Accounts.Count != 1 || local <= 0 || (sessionId > 0 && sessionId != local) ||
                    !string.Equals(SessionService.BareName(target.UserName), SessionService.BareName(SessionService.CurrentUser),
                        StringComparison.OrdinalIgnoreCase)) return unknown;
                string bound = GetBoundPath(target.UserName);
                return !string.IsNullOrWhiteSpace(bound) &&
                    string.Equals(BgiInstallation.Resolve(bound), physical, StringComparison.OrdinalIgnoreCase)
                    ? null : unknown;
            }
            string root = Path.GetDirectoryName(physical)!;
            // Directory.Exists suppresses access errors. Only a confirmed
            // missing leaf can be ignored, never a present but unreadable one.
            static string? Folder(string dir)
            {
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.Directory) == 0)
                        throw new InvalidDataException("BetterGI 目录类型无效。");
                }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
                return BgiInstallation.ResolveDirectory(dir);
            }
            string? physicalLog = Folder(Path.Combine(root, "log"));
            string? physicalUser = writableData ? Folder(Path.Combine(root, "User")) : null;
            string? physicalGroups = writableData ? Folder(Path.Combine(root, "User", "ScriptGroup")) : null;
            static bool SameFolder(string? physical, string dir, string sub) => physical != null &&
                string.Equals(physical, Folder(Path.Combine(dir, sub)), StringComparison.OrdinalIgnoreCase);
            bool Shared(string? candidate)
            {
                if (string.IsNullOrWhiteSpace(candidate)) return false;
                string path = Normalize(candidate);
                string? dir = Path.GetDirectoryName(path);
                if (string.IsNullOrEmpty(dir) || !Path.IsPathFullyQualified(path)) return true;
                if (string.Equals(root, dir, StringComparison.OrdinalIgnoreCase)) return true;
                string? peer = Folder(dir);
                if (peer == null) return false;
                return string.Equals(root, peer, StringComparison.OrdinalIgnoreCase) ||
                    SameFolder(physicalLog, peer, "log") ||
                    writableData && (SameFolder(physicalUser, peer, "User") ||
                        SameFolder(physicalGroups, peer, Path.Combine("User", "ScriptGroup")));
            }

            // Include hidden local accounts. Pinning is optional for legacy BgiPaths.
            foreach (var other in cfg.Accounts)
                if (other.Id != accountId && AccountScope.UsesLocalDelivery(other) && Shared(GetBoundPath(other.UserName)))
                    return writableData ? "其他本机会话已绑定同一 BetterGI 安装、配置或日志目录，请分开后重试。"
                        : "其他本机会话已绑定同一 BetterGI 安装或日志目录，请分开后重试。";

            string liveConflict = writableData ? "其他会话正在使用同一 BetterGI 安装、配置或日志目录，请确认后重试。"
                : "其他会话正在使用同一 BetterGI 安装或日志目录，请确认后重试。";
            int possible = 0;
            foreach (var instance in TaskInstances(refresh))
            {
                if (sessionId > 0 && instance.SessionId == sessionId || !Shared(instance.ExePath)) continue;
                if (sessionId > 0 || instance.SessionId <= 0 || possible != 0 && possible != instance.SessionId)
                    return liveConflict;
                possible = instance.SessionId;
            }
            candidate = possible;
            return possible == 0 ? null : liveConflict;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return unknown;
        }
    }
}
