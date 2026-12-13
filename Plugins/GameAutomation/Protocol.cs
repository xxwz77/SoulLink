// Only framework types cross the two independently unloadable module contexts.
global using RunMatchedV1 = System.Func<string, string, System.Action<string>,
    System.Func<System.Threading.CancellationToken, System.Threading.Tasks.Task<System.IDisposable>>,
    System.Func<bool>, System.Func<string, System.Threading.CancellationToken, System.Threading.Tasks.Task>,
    System.Threading.CancellationToken, System.Threading.Tasks.Task>;
global using RunRoutesV1 = System.Func<string, System.Action<string, string>,
    System.Func<System.Threading.CancellationToken, System.Threading.Tasks.Task<System.IDisposable>>,
    System.Func<bool>, System.Threading.CancellationToken, System.Threading.Tasks.Task>;
global using ObserveExecutionV1 = System.Func<string, string, System.Action<string, string?>, System.IDisposable?>;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.CoopSeat;

internal sealed record Job(string Root, int Seat, string Settings, string Self, string Host, string[] Members,
    string Avatar, string[] Routes, string? GamePath, bool Solo = false, bool NotifyLaunch = false, bool TestGuest = false,
    bool ExitOnly = false, bool Watch = false, string TeamName = "", bool Rotation = false)
{
    internal const string DiagnosticSignal = "diagnostic-v1";
    public bool Diagnostics { get; init; }

    internal bool IsGuestRelease => Seat == 0 && ExitOnly && !TestGuest && !Solo && !NotifyLaunch &&
        Host is { Length: 9 or 10 } && Host[0] != '0' && Host.All(char.IsAsciiDigit) &&
        Root == "" && Settings == "" && Self == "" && Members is [] && Routes is [] && GamePath == null;
}
internal sealed record Signal(string Kind, string Value = "");

internal static class ExecutionDiagnostics
{
    internal const string Guest = "guest";
    internal const string Solo = "solo";
    internal const string Pots = "pots";

    internal static string Task(Job job) => job.IsGuestRelease || job.Seat != 0 ? Guest : job.Solo ? Solo : Pots;
    internal static bool KnownTask(string task) => task is Guest or Solo or Pots;

    internal static string? Phase(string code) => code switch
    {
        "dispatch" => "正在请求目标会话执行",
        "worker" => "已核验并连接目标会话工作进程",
        "assets" => "正在校验执行资源",
        "game-check" => "正在检查本会话的游戏和 BetterGI",
        "game-path" => "正在核验已绑定的原神位置",
        "launch-wait" => "等待本机错峰启动",
        "game-launch" => "正在启动原神",
        "game-dispatched" => "已确认原神进程可用",
        "capture" => "等待原神前台窗口和画面",
        "login" => "等待用户完成原神登录或选服",
        "verification" => "等待用户完成原神安全验证",
        "updating" => "等待原神资源更新",
        "world" => "已确认进入世界",
        "prepare-world" => "正在核对单人世界和权限",
        "solo-world" => "已复核单人世界和加入权限",
        "guest-script" => "正在准备团购占位脚本",
        "guest-ready" => "团购小号脚本已启动",
        "guest-positioned" => "已确认小号到达占位点",
        "guest-returned" => "已确认小号返回单人世界",
        "guest-release" => "正在核对并离开原车",
        "guest-route-2P" => "正在验证 2P 占位路线",
        "guest-route-3P" => "正在验证 3P 占位路线",
        "guest-route-4P" => "正在验证 4P 占位路线",
        "route-07" => "正在执行 07 线",
        "route-08" => "正在执行 08 线",
        "route-09" => "正在执行 09 线",
        "route-10" => "正在执行 10 线",
        "route-99" => "正在执行 99 线",
        "pots-account" => "正在核对盗罐游戏账号",
        "pots-team" => "正在选择队伍和出战角色",
        "pots-wait" => "等待联机队员就绪",
        "pots-party" => "正在核对房主并组队",
        "pots-party-ready" => "已确认联机队伍",
        "pots-return" => "正在退出本轮并核对单人世界",
        _ => null
    };

    internal static string? EntryPhase(string value) => value switch
    {
        "请保持原神窗口在前台" or "等待原神前台窗口" or "等待原神窗口画面" => "capture",
        "登录界面，请完成登录" or "选服界面，请确认服务器" => "login",
        "安全验证，请手动完成" => "verification",
        "游戏资源更新提示，核对确认按钮" or "正在更新游戏资源，等待更新完成" or "游戏更新需要手动确认，请检查提示" => "updating",
        "已进入世界" => "world",
        "已确认单人世界，世界权限为确认后可加入" => "solo-world",
        _ => null
    };

    internal static string? StatePhase(string value) => value switch
    {
        "dispatched" => "game-dispatched",
        "ready" => "guest-ready",
        "positioned:2" or "positioned:3" or "positioned:4" => "guest-positioned",
        "left:2" or "left:3" or "left:4" => "guest-returned",
        _ => null
    };

    internal static string ErrorCode(Exception error) => error.GetBaseException() switch
    {
        EndOfStreamException or ObjectDisposedException => "disconnected",
        TimeoutException => "timeout",
        OperationCanceledException => "stopped",
        UnauthorizedAccessException => "unauthorized",
        FileNotFoundException or DirectoryNotFoundException => "file-missing",
        InvalidDataException or JsonException or ArgumentException => "invalid-data",
        IOException => "io",
        _ => "failed"
    };

    internal static string? Reason(string code) => code switch
    {
        "bettergi-running" => "本会话仍在运行 BetterGI",
        "game-missing" => "请打开原神或绑定原神位置",
        "game-path-invalid" => "已绑定的原神位置不可用",
        "busy" => "执行器不可用或本会话已有任务",
        "capture-failed" => "原神前台窗口画面采集失败",
        "teleport-locked" => "路线传送锚点未解锁",
        "navigation" => "未能核实地图、路线位置或队伍状态",
        "game-account-mismatch" => "当前原神账号与派单账号不符",
        "disconnected" => "目标会话工作进程已断开",
        "timeout" => "等待超时",
        "stopped" => "任务取消或会话授权撤销",
        "unauthorized" => "未通过目标会话或任务授权核验",
        "file-missing" => "必要文件或资源缺失",
        "invalid-data" => "任务配置、资源或工作进程回执无效",
        "io" => "无法读取文件或与工作进程通信",
        "launch-worker" => "无法启动或连接目标会话工作进程",
        "failed" => "当前阶段未能完成",
        _ => null
    };
}

internal static class GuestDispatch
{
    internal const string V1 = "coop-guest-v1";
    internal const string V2 = "coop-guest-v2";

    internal static bool Accepts(string operation, Job? job) =>
        job is { Seat: >= 2 and <= 4, TestGuest: false, Solo: false, ExitOnly: false, Root: { } root } &&
        (operation == V2 ? root.Length == 0 : operation == V1 && Path.IsPathFullyQualified(root));
}

// Only these five reviewed AutoHoeing routes. The bundled JS has different commands under the same names.
internal static class PotRoutes
{
    internal static readonly string[] GuestGroups = ["2P", "3P", "4P"];
    internal const string LeaveHost = "coop-leave-host-v1";
    internal const string RotationV2 = "pots-rotation-v2";
    internal static string AvatarKey(string name) => name.Trim() switch
    {
        "枫原万叶" => "万叶", "哥伦比娅" => "少女", var value => value
    };
    internal static bool ValidName(string? name) => name is { Length: > 0 and <= 32 } &&
        name.Trim() == name && !name.Any(c => char.IsControl(c) || char.IsSurrogate(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);
    internal const string ExitProbe = "solo-exit-v1";
    internal const string Exited = "已验证退出联机并返回单人世界";
    internal const string AlreadySolo = "已验证游戏操作，当前已是单人世界，未测试退出";
    public static readonly Dictionary<string, string> Hashes = new()
    {
        ["07"] = "A422A8609922B02E9ABAAABC82582DB595E204392F0DE018429DD6BB4709FDAD",
        ["08"] = "B56F5BA063A299478E2D04CB931697EDC8BCC824E75B99815DC4879A1A6AD767",
        ["09"] = "394FAF7E3406DDE371F25EC50654E02FA33C292B33EA14B4DE632A038BD1EE84",
        ["10"] = "8D01C97AA9A15DC1D93E7803A000F9D2657341AEE4FC7A8E62FF5A59DBDD2578",
        ["99"] = "8434E1B2D8D14109074535E7AEF589E4BC2BD67B2CBB43280C3014A36C620DF0"
    };

    public static string Resolve(string folder, string id)
    {
        if (!Hashes.TryGetValue(id, out var hash)) throw new InvalidDataException("未知路线。");
        var path = Directory.EnumerateFiles(folder, id + "*.json").Single();
        using var file = File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(file)) != hash)
            throw new InvalidDataException($"路线 {id} 与已核对的联机版本不一致。");
        return path;
    }

    public static bool Valid(string[] routes, bool solo = false) => routes.Length > 0 && (solo || routes[0] != "99") &&
        Hashes.Keys.Where(routes.Contains).SequenceEqual(routes);

    internal static bool ValidJob(Job job)
    {
        static bool Uid(string uid) => uid is { Length: 9 or 10 } && uid[0] != '0' && uid.All(char.IsAsciiDigit);
        if (job.Seat != 0 || !Uid(job.Self) || job.Root != "" || job.Settings != "" || job.NotifyLaunch) return false;
        if (job.ExitOnly && !job.TestGuest || job.TestGuest && job.Rotation) return false;
        if (job.TestGuest) return job.Solo && (job.ExitOnly ? job.Routes.Length == 0 :
            job.Routes.Length > 0 && GuestGroups.Where(job.Routes.Contains).SequenceEqual(job.Routes)) &&
            job.Members.Length == 0 && job.Host == "" && job.Avatar == "";
        if (!Valid(job.Routes, job.Solo) || !ValidName(job.Avatar) ||
            ((job.Rotation || job.TeamName != "") && !ValidName(job.TeamName))) return false;
        if (job.Solo) return job.Members.Length == 0 && job.Host == "";
        return (job.Rotation ? job.Members.Length is >= 2 and <= 4 : job.Members.Length == 4) && job.Members.All(Uid) &&
            job.Members.Contains(job.Host) && job.Members.Contains(job.Self) &&
            job.Members.Distinct().Count() == job.Members.Length;
    }

    internal static bool ValidQueue(IReadOnlyDictionary<string, Job> jobs) =>
        jobs.Count is >= 1 and <= 4 && jobs.Values.Select(j => j.Self).Distinct().Count() == jobs.Count &&
        jobs.All(p => !string.IsNullOrWhiteSpace(p.Key) && !p.Value.Solo && !p.Value.TestGuest &&
            p.Value.GamePath == null && ValidJob(p.Value with { Solo = true }) && Valid(p.Value.Routes) &&
            p.Value.Routes.SequenceEqual(jobs.Values.First().Routes));

    internal static bool ValidGroup(IReadOnlyDictionary<string, Job> jobs)
    {
        if (jobs.Count is < 1 or > 4 || jobs.Any(p => string.IsNullOrWhiteSpace(p.Key) || !ValidJob(p.Value))) return false;
        var first = jobs.Values.First();
        if (jobs.Values.Any(j => j.Rotation)) return false;
        if (first.Routes.Contains("07") && !jobs.Values.Any(j => j.Avatar == "万叶")) return false;
        if (first.Solo) return jobs.Count == 1;
        var ids = jobs.Values.Select(j => j.Self).ToHashSet();
        return ids.Count == jobs.Count && jobs.Values.All(j => !j.Solo && j.Host == first.Host &&
            j.Routes.SequenceEqual(first.Routes) && ids.SetEquals(j.Members));
    }
}

// Framed messages bound peer memory even on premature EOF or an invalid length.
internal static class Wire
{
    public static async Task Write<T>(Stream pipe, T message, CancellationToken ct)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        if (body.Length > 65536) throw new InvalidDataException();
        await pipe.WriteAsync(BitConverter.GetBytes(body.Length), ct);
        await pipe.WriteAsync(body, ct);
        await pipe.FlushAsync(ct);
    }

    public static async Task<T> Read<T>(Stream pipe, CancellationToken ct) where T : class
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, ct);
        int n = BitConverter.ToInt32(header);
        if (n is <= 0 or > 65536) throw new InvalidDataException("无效工作进程消息。");
        var body = new byte[n];
        await pipe.ReadExactlyAsync(body, ct);
        return JsonSerializer.Deserialize<T>(body) ?? throw new InvalidDataException();
    }
}
