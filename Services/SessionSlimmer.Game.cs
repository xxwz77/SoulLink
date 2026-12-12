using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;

namespace SoulLink.Services;

public static partial class SessionSlimmer
{
    private enum GameAction { End, Trim }

    private sealed record GameRule(string Label, GameAction Action, string? Package, string? Publisher,
        string? SystemApp = null);

    private static readonly Dictionary<string, GameRule> GameRules = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GameBar"] = new("Xbox 游戏栏", GameAction.End, "Microsoft.XboxGamingOverlay", "8wekyb3d8bbwe"),
        ["GameBarFTServer"] = new("Xbox 游戏栏辅助进程", GameAction.End, "Microsoft.XboxGamingOverlay", "8wekyb3d8bbwe"),
        ["GameBarPresenceWriter"] = new("Xbox 游戏状态通知", GameAction.End, null, null),
        ["GetHelp"] = new("获取帮助", GameAction.End, "Microsoft.GetHelp", "8wekyb3d8bbwe"),
        ["PilotshubApp"] = new("反馈中心", GameAction.End, "Microsoft.WindowsFeedbackHub", "8wekyb3d8bbwe"),
        ["SearchHost"] = new("Windows 搜索", GameAction.Trim, null, null, "MicrosoftWindows.Client.CBS_cw5n1h2txyewy"),
        ["SearchApp"] = new("Windows 搜索", GameAction.Trim, null, null, "Microsoft.Windows.Search_cw5n1h2txyewy"),
        ["Widgets"] = new("Windows 小组件", GameAction.Trim, "MicrosoftWindows.Client.WebExperience", "cw5n1h2txyewy"),
        ["WidgetBoard"] = new("Windows 小组件面板", GameAction.Trim, "MicrosoftWindows.Client.WebExperience", "cw5n1h2txyewy"),
        ["WinStore.App"] = new("Microsoft Store 界面", GameAction.Trim, "Microsoft.WindowsStore", "8wekyb3d8bbwe")
    };

    internal sealed record GameProcess(int Pid, string Name, string Path, long Started);

    internal sealed class GamePreview
    {
        private int _used;

        internal GamePreview(RdpSessionOperation.Session? login, string user, IEnumerable<GameProcess> targets, string message)
        {
            Login = login;
            User = user;
            Targets = Array.AsReadOnly(targets.ToArray());
            Message = message;
        }

        internal RdpSessionOperation.Session? Login { get; }
        internal string User { get; }
        internal IReadOnlyList<GameProcess> Targets { get; }
        internal bool Valid => Login != null;
        internal bool Any => Targets.Count != 0;
        internal string Message { get; }
        internal bool TryUse() => Interlocked.Exchange(ref _used, 1) == 0;
    }

    internal static GamePreview PreviewGame(RdpSessionOperation.Session login, string user)
    {
        user = user.Trim();
        if (!CanRunGameSlim(login, user, out string reason)) return new(null, user, [], reason);
        HashSet<string> available = EnabledGameNames();
        var targets = new List<GameProcess>();
        int skipped = 0;
        var processes = ReadGameProcesses(login, available, out int unreadable);
        foreach (var process in processes)
        {
            if (process.Started < login.LogonTime || !GameRules.TryGetValue(process.Name, out var rule) ||
                !PermitsGameImage(process, rule))
                skipped++;
            else
                targets.Add(process);
        }
        skipped += unreadable;
        if (!CanRunGameSlim(login, user, out reason)) return new(null, user, [], reason);

        var lines = targets.OrderBy(item => GameRules[item.Name].Action).ThenBy(item => item.Name)
            .ThenBy(item => item.Pid).Select(item =>
            {
                var rule = GameRules[item.Name];
                string action = rule.Action == GameAction.End ? "退出" : "仅暂时回收工作集";
                return $"{action} · {rule.Label} · {item.Name} ({item.Pid})";
            }).ToList();
        if (lines.Count == 0) lines.Add("当前会话中没有符合游戏精简范围的进程。");
        else
        {
            lines.Add("只执行这一次。已打开的游戏栏、获取帮助或反馈中心窗口可能关闭。");
            if (targets.Any(item => GameRules[item.Name].Action == GameAction.Trim))
                lines.Add("工作集回收后，程序再次使用内存时可能重新加载相关页面。");
        }
        if (skipped > 0) lines.Add($"已跳过 {skipped} 个身份或安装路径无法核验的候选进程。");
        return new(login, user, targets, string.Join(Environment.NewLine, lines));
    }

    internal static Result ApplyGame(RdpSessionOperation.Session login, string user, GamePreview preview, Func<bool> granted)
    {
        const string changed = "授权、清理设置或 Windows 登录会话已变化，游戏精简已停止。";
        var result = new Result();
        if (granted == null || !preview.Valid || !preview.Any || preview.Login != login ||
            !string.Equals(preview.User, user.Trim(), StringComparison.OrdinalIgnoreCase) || !preview.TryUse())
        {
            result.Message = "请重新预览当前 RDP 会话的游戏精简范围。";
            return result;
        }

        bool Authorized() => RdpSessionOperation.IsAuthorized(granted) && IsCurrentSlimLogin(login) &&
            App.Config?.Settings?.SessionSlimKillEnabled == true && RdpSessionOperation.IsAuthorized(granted);
        if (!CanRunGameSlim(login, user, out string reason) || !Authorized())
        {
            result.Message = reason.Length == 0 ? changed : reason;
            return result;
        }

        int trimmed = 0;
        var details = new List<string>();
        foreach (var target in preview.Targets)
        {
            if (!Authorized())
            {
                details.Add(changed);
                break;
            }
            string name = $"{target.Name} ({target.Pid})";
            if (target.Started < login.LogonTime || !GameRules.TryGetValue(target.Name, out var rule) ||
                !EnabledGameNames().Contains(target.Name) || !PermitsGameImage(target, rule))
            {
                details.Add($"已跳过 · {name} · 清理设置、身份或路径已变化");
                continue;
            }

            bool Commit() => Authorized() && EnabledGameNames().Contains(target.Name);
            bool end = rule.Action == GameAction.End;
            bool ok = end
                ? TryEndProcess(target.Pid, login.Id, login.OwnerSid, target.Name, target.Started, target.Path, out var error, Commit)
                : TryTrimGameProcess(target, login, Commit, out error);
            if (!ok)
            {
                details.Add($"未确认 · {name} · {error}");
                continue;
            }

            if (end) result.Killed++;
            else trimmed++;
            result.Names.Add(name);
            details.Add($"{(end ? "已退出" : "已回收工作集")} · {name}");
        }

        details.Insert(0, $"已确认退出 {result.Killed} 个外围进程，已对 {trimmed} 个进程执行暂时性工作集回收。");
        result.Message = string.Join(Environment.NewLine, details);
        return result;
    }

    private static bool CanRunGameSlim(RdpSessionOperation.Session login, string user, out string message)
    {
        message = App.Config?.Settings?.SessionSlimKillEnabled != true ? "会话瘦身进程清理已关闭。" :
            !HasGameSlimPrivileges() ? "游戏精简需要管理员权限。" :
            RdpSessionOperation.IsDesktopExiting || login.State != "Active" || login.Protocol != 2 ||
            !IsCurrentSlimLogin(login) || SessionOwnerSid(login.Id, user) != login.OwnerSid ||
            RdpSessionOperation.ResolveOwner(user) != login.OwnerSid
                ? "无法核验当前已连接的 RDP 子会话及其 Windows 用户。" : "";
        return message.Length == 0;
    }

    private static HashSet<string> EnabledGameNames()
    {
        lock (KillListGate)
        {
            var names = new HashSet<string>(GameRules.Keys, StringComparer.OrdinalIgnoreCase);
            var settings = App.Config?.Settings;
            names.ExceptWith(NeverKill);
            if (settings?.SessionSlimDisabled is { } disabled)
                names.ExceptWith(disabled.Select(Normalize));
            if (settings?.BgiPaths is { } paths)
                names.ExceptWith(paths.Values.Select(path => Normalize(Path.GetFileName(path))));
            return names;
        }
    }

    private static bool PermitsGameImage(GameProcess process, GameRule rule)
    {
        try
        {
            string path = process.Path;
            if (!Path.IsPathFullyQualified(path) ||
                !string.Equals(path, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(path), process.Name + ".exe", StringComparison.OrdinalIgnoreCase))
                return false;

            if (rule.SystemApp is { } app)
            {
                var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (windows.Length == 0 ||
                    !string.Equals(Path.GetDirectoryName(path), Path.Combine(windows, "SystemApps", app), StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            else if (rule.Package is { } package)
            {
                var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (programs.Length == 0) return false;
                var root = Path.Combine(programs, "WindowsApps") + Path.DirectorySeparatorChar;
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return false;
                var relative = path.AsSpan(root.Length);
                int separator = relative.IndexOf(Path.DirectorySeparatorChar);
                if (separator < 0) return false;
                var directory = relative[..separator];
                if (!directory.StartsWith(package + "_", StringComparison.OrdinalIgnoreCase) ||
                    !directory.EndsWith("_" + rule.Publisher, StringComparison.OrdinalIgnoreCase)) return false;
            }
            else if (!string.Equals(Path.GetDirectoryName(path), Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase))
                return false;

            return BrokerProgramProtocol.IsProtectedImage(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            return false;
        }
    }
}
