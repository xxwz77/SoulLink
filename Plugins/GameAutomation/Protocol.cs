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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.CoopSeat;

internal sealed record CoordinatorTicket(int Pid, string Endpoint);

internal sealed record Job(string Root, int Seat, string Settings, string Self, string Host, string[] Members,
    string Avatar, string[] Routes, string? GamePath, bool Solo = false, bool NotifyLaunch = false, bool TestGuest = false,
    bool ExitOnly = false, bool Watch = false, string TeamName = "", bool Rotation = false, bool SaveScreenshots = false)
{
    internal const string DebugScreenshots = "debug-screenshots";
    internal const string DebugScreenshotPaths = "debug-screenshot-paths";
    internal const string DiagnosticSignal = "diagnostic-v1";
    public bool Diagnostics { get; init; }
    // Set by the executor for a negotiated formal guest dispatch only.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RestartGuest { get; init; }
    public bool MavuikaTravel { get; init; }
    public bool RideEvents { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PotRoutesV2 { get; init; }
    public bool ReloginUsed { get; init; }
    public CoordinatorTicket? Coordinator { get; init; }
    internal const string FileRouteCapability = "bgi-file-route-v1";
    internal const int FileLimit = 4 * 1024 * 1024;
    public byte[]? FileRoute { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FightScripts? Fight { get; init; }
    // Bound exclusively by the desktop after validating the submitted job.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? ModuleScript { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? MatchImage { get; init; }
    // Local-only nickname crops for the peers this seat must verify in this round.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, byte[]>? PotRoleImages { get; init; }
    public ResourceCopy? MapData { get; init; }
    public Dictionary<string, byte[]>? RouteData { get; init; }

    // A distinct, empty job. Never accept a route, guest, script or executable as a preflight.
    internal const string EnsureWorld = "ensure-world-ready-v1";
    internal static Job WorldProbe() => new("", 0, EnsureWorld, "", "", [], "", [], null, ExitOnly: true);
    internal bool IsWorldProbe => ExitOnly && Settings == EnsureWorld && Seat == 0 && Root == "" &&
        Self == "" && Host == "" && Members is [] && Routes is [] && Avatar == "" && GamePath == null &&
        !Solo && !NotifyLaunch && !TestGuest && !Watch && TeamName == "" && !Rotation && !SaveScreenshots &&
        !RideEvents && !PotRoutesV2 && !ReloginUsed && !MavuikaTravel && Fight == null && FileRoute == null &&
        RouteData == null && MapData == null && Coordinator == null && ModuleScript == null && PotRoleImages == null;

    internal bool IsGuestRelease => PotRoleImages == null && ModuleScript == null && FileRoute == null && Seat == 0 && ExitOnly && !TestGuest && !Solo && !NotifyLaunch &&
        Host is { Length: 9 or 10 } && Host[0] != '0' && Host.All(char.IsAsciiDigit) &&
        Root == "" && Settings == "" && Self == "" && Members is [] && Routes is [] && GamePath == null;
}
internal sealed record FightScripts(string[] Scripts, int TimeoutSeconds, bool Auto,
    string EndDelay = "0.4;钟离,1.4;", string DetectDelay = "0.4")
{
    // Read only positions[].action. No JsonDocument, strategy lookup or
    // second copy of route text for navigation, collection or inline scripts.
    internal static bool Required(ReadOnlySpan<byte> route)
    {
        if (route.StartsWith(System.Text.Encoding.UTF8.Preamble)) route = route[3..];
        var reader = new Utf8JsonReader(route);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool positions = reader.ValueTextEquals("positions"u8);
            if (!reader.Read()) throw new JsonException();
            if (!positions || reader.TokenType != JsonTokenType.StartArray) { reader.Skip(); continue; }
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); continue; }
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    bool action = reader.ValueTextEquals("action"u8);
                    if (!reader.Read()) throw new JsonException();
                    if (action && reader.TokenType == JsonTokenType.String &&
                        (reader.ValueTextEquals("fight"u8) || reader.ValueSpan.Length>5 &&
                            (reader.ValueIsEscaped || reader.ValueSpan[0] is <=32 or >=128 || reader.ValueSpan[^1] is <=32 or >=128) &&
                            reader.GetString()?.Trim()=="fight")) return true;
                    reader.Skip();
                }
            }
        }
        return false;
    }
}
internal sealed record ResourceCopy(string Directory, Dictionary<string, string> Files);
internal sealed record Signal(string Kind, string Value = "");

internal static class DebugScreenshotPath
{
    internal const string PreferredRoot = @"D:\SoulLink\DebugShots";
    internal const string TempRoot = @"%TEMP%\SoulLink\DebugShots";
    internal const string SharedNotice = "调试截图 · D 盘 · ";
    internal const string TempNotice = "调试截图 · 会话临时目录 · ";

    internal static string? ForAccount(string? account)
    {
        if (string.IsNullOrEmpty(account)) return null;
        var user = account[(account.LastIndexOf('\\') + 1)..];
        if (user.Length is 0 or > 256 || user.EndsWith('.') || user.EndsWith(' ') ||
            user.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        return Path.Combine(PreferredRoot, user);
    }

    internal static string? PreferredFor(string? account)
    {
        if (ForAccount(account) is not { } candidate) return null;
        try
        {
            if (new DriveInfo(PreferredRoot[..3]).DriveType == DriveType.Network) return null;
            for (DirectoryInfo? part = new(candidate); part != null; part = part.Parent)
                if (!part.Exists || (part.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            return candidate;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal static (bool Shared, string Run)? FromNotice(string text)
    {
        bool shared = text.StartsWith(SharedNotice, StringComparison.Ordinal);
        if (!shared && !text.StartsWith(TempNotice, StringComparison.Ordinal)) return null;
        var run = text[(shared ? SharedNotice : TempNotice).Length..];
        return run.Length is > 0 and <= 80 && run.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? (shared, run) : null;
    }
}

internal static class ExecutionDiagnostics
{
    internal const string Guest = "guest";
    internal const string Solo = "solo";
    internal const string Pots = "pots";

    internal static string Task(Job job) => job.IsWorldProbe ? Job.EnsureWorld : job.IsGuestRelease || job.Seat != 0 ? Guest : job.Solo ? Solo : Pots;
    internal static bool KnownTask(string task) => task is Guest or Solo or Pots or Job.EnsureWorld;

    internal static string? Phase(string code) => code switch
    {
        "dispatch" => "正在请求目标会话执行",
        "session-wait" => "目标账号会话尚未就绪，正在重试连接",
        "worker" => "已核验并连接目标会话工作进程",
        "assets" => "正在校验执行资源",
        "game-check" => "正在检查本会话的游戏和 BetterGI",
        "guest-restart" => "正在按发车设置关闭本会话的原神",
        "guest-exited" => "已确认本会话原神退出，准备重新启动",
        "window-restore" => "正在还原原神窗口",
        "window-iconic" => "原神窗口已最小化，等待还原",
        "window-keyboard" => "原神窗口尚未获得键盘焦点",
        "window-focus-request" => "已请求原神窗口获得键盘焦点，等待确认",
        "window-focus-denied" => "原神窗口未接受键盘焦点请求",
        "window-caption-skip" => "原神没有可安全点击的标题栏或窗口状态已变化，已跳过点击",
        "window-caption-denied" => "原神窗口未接受标题栏点击或响应超时",
        "window-caption-request" => "已尝试点击原神标题栏，等待确认键盘焦点",
        "window-caption-focused" => "尝试点击原神标题栏后已确认键盘焦点",
        "window-desktop" => "已发送 Win+D，正在切回原神",
        "game-path" => "正在核验已绑定的原神位置",
        "launch-wait" => "等待本机错峰启动",
        "game-launch" => "正在启动原神",
        "game-foreground-granted" => "已授予新启动的原神前台权限，等待确认窗口焦点",
        "game-foreground-pending" => "未授予启动时的前台权限，等待核对原神窗口",
        "game-dispatched" => "已确认原神进程可用",
        "capture" => "尝试激活原神窗口，等待前台画面",
        "window" => "等待本会话唯一可验证的原神窗口",
        "foreground" => "请保持原神窗口在前台",
        "geometry" => "等待原神窗口尺寸稳定（16:9）",
        "frame-wait" => "窗口已绑定，等待新画面",
        "frame" => "已收到原神窗口画面",
        "screen-unknown" => "已有画面，等待识别游戏界面",
        "door" => "已识别开门提示",
        "door-click" => "已点击进入，等待世界加载",
        "loading" => "游戏加载中",
        _ when code.StartsWith("retry-", StringComparison.Ordinal) && code.Length == 14 && code[6..].All(char.IsAsciiHexDigit)
            => $"正在重建窗口采集 · 0x{code[6..]}",
        "login" => "等待用户完成原神登录或选服",
        "verification" => "等待用户完成原神安全验证",
        "updating" => "等待原神资源更新",
        "world" => "已确认进入世界",
        "prepare-world" => "正在核对单人世界和权限",
        "solo-world" => "已复核单人世界和加入权限",
        "shots-start" => @"调试截图已开启，保存在目标会话的 %TEMP%\SoulLink\DebugShots",
        "shots-start-path" => "调试截图已开启，目录见保存截图说明",
        "shots-failed" => "调试截图写入失败，请检查截图目录权限和剩余空间",
        "guest-script" => "正在准备团购占位脚本",
        "guest-search" => "正在搜索本车房主",
        "guest-apply" => "已点击申请加入，等待房主放行",
        "guest-apply-again" => "已再次点击申请加入，等待房主放行",
        "guest-query" => "正在检查 UID 搜索结果",
        "guest-search-retry" => "未找到唯一可申请的玩家，稍后重新搜索",
        "guest-not-found" => "未搜索到房主，稍后重试",
        "guest-entry-denied" => "无法进入房主世界，等待开放联机后重试",
        "guest-name-mismatch" => "昵称截图与搜索结果不符，稍后重试",
        "guest-join-waiting" => "已申请加入，等待进入房主世界",
        "guest-check" => "正在确认游戏内队伍编号",
        "guest-entered" => "已确认入队，准备按游戏内编号占位",
        "guest-endpoint" => "正在核对占位终点和队伍编号",
        "guest-saving" => "正在打开 F2 节能占位界面",
        "guest-rest" => "已确认节能占位，暂停连续采集",
        "guest-joined" => "已进入并核实本车房主世界",
        "guest-ready" => "团购小号脚本已启动",
        "guest-positioned" => "已确认小号到达占位点",
        "guest-returned" => "已确认小号返回单人世界",
        "guest-release" => "正在核对并离开原车",
        "guest-route-2P" => "正在验证 2P 占位路线",
        "guest-route-3P" => "正在验证 3P 占位路线",
        "guest-route-4P" => "正在验证 4P 占位路线",
        "transform-displacement" => "已按 T，等待小地图位移",
        "transform-landing" => "已检测到附身位移，等待落点稳定",
        "navigation-start" => "开始地图追踪，按小地图圆心和固定导航线定位",
        "navigation-rendered" => "地图追踪完成，已显示导航线",
        "navigation-no-frame" => "地图追踪完成，未确认导航线显示",
        "map-reject-layer" => "未确认地下图层，重新定位",
        "map-reject-projection" => "详情页无法复核地图位置，重新定位",
        "map-reject-badge" => "未确认锚点楼层标记，重新定位",
        "map-reject-ring" => "未确认锚点选中圆环，重新定位",
        "map-reject-action" => "未确认传送按钮，重新定位",
        "map-reject-header" => "未确认锚点类型或区域，重新定位",
        "map-reject-detail" => "目标详情未通过连续画面核验，重新定位",
        "map-choice" => "按模板选择传送菜单中的目标行",
        "climb-approach" => "对准攀爬方向",
        "climb-icons" => "已识别攀爬图标",
        "climb-front" => "已正面贴墙",
        "map-open" => "等待大地图稳定",
        "map-region" => "核对地图区域",
        "fly-detach" => "起飞时误攀墙，脱离后重新对准路线",
        "map-region-pan" => "未找到目标区域入口，从当前地图定位并拖动",
        "map-pan" => "拖动并重新定位地图",
        "map-zoom" => "校准地图缩放",
        "map-zoom-wheel" => "滚轮微调地图比例",
        "map-zoom-slider" => "按滑块中心调整地图比例",
        "map-zoom-redrag" => "滑块未响应，按实测位置补拖",
        "map-confirm-repress" => "原传送按钮仍可用，补按确认键",
        "map-recover-2" => "重新定位并传送 · 第 2 次",
        "map-recover-3" => "重新定位并传送 · 第 3 次",
        "map-target" => "定位并核对目标锚点",
        "map-detail" => "核对选中位置和传送选项",
        "map-layer-ground" => "切回地表地图定位",
        "teleport-loading" => "已点击传送，等待游戏画面返回",
        "teleport-position" => "等待落点坐标稳定",
        "seat-position-retry" => "小地图坐标暂时丢失，已松键，等待重新定位",
        "seat-heading-retry" => "已定位，等待连续画面确认角色三角箭头",
        "seat-resume-straight" => "回正后连续两帧箭头与原移动方向、路线一致，恢复直行",
        "seat-fix-restored" => "小地图定位已恢复，继续当前节点",
        "solo-retry-1" => "单人移动受阻，重新定位并调整朝向（1/2）",
        "solo-retry-2" => "单人移动仍受阻，重新定位并调整按键（2/2）",
        _ when code.StartsWith("node-", StringComparison.Ordinal) && code.Length is >= 6 and <= 10 &&
            code[5..].All(char.IsAsciiDigit) => $"执行路线节点 {code[5..]}",
        "route-07" => "正在执行 07 线",
        "route-08" => "正在执行 08 线",
        "route-09" => "正在执行 09 线",
        "route-10" => "正在执行 10 线",
        "route-file" => "正在执行本次选择的 BGI 路线",
        "line-contact" => "地面持续受阻，按原路线转角和横向偏差调整站位",
        "line-reanchor" => "重新确认路线位置和朝向",
        "camera-recenter" => "视角回正",
        "pot-face-retry" => "镜头未对准，已松键，正在复核位置和朝向",
        "pot-move-retry" => "路线偏移，已松键，正在核对位置并接回当前路段",
        "pot-replay" => "当前位置未能校正，核对身份后从本段传送点重试，沿原路线赶往目标，跳过已完成的集合和战斗",
        "camera-difference" => "已从小地图明暗变化测得镜头方向，正在核对剩余转角",
        "camera-edge" => "已从小地图扇形边缘测得镜头方向，正在核对剩余转角",
        "route-advance" => "已沿下一段航线前进，跳过普通途经点",
        "ground-flow" => "小地图特征不足，正在按地形位移短时续行",
        "travel-party-unknown" => "未能核实队伍，继续普通移动",
        "travel-party-skip" => "当前队伍不满足火神切换条件，继续普通移动",
        "travel-rider" => "已确认玛薇卡出战",
        "travel-party-found" => "已识别玛薇卡所在队位",
        "travel-switch-failed" => "切换未确认，按路线继续移动",
        "travel-changed" => "出战角色已改变，重新核对赶路角色",
        "travel-mount-input" => "已长按元素战技，等待确认提速",
        "travel-mounted" => "已连续确认火神骑行图标",
        "travel-ready" => "已确认火神技能可用",
        "travel-toggle" => "已确认摩托上车图标，点按切换形态",
        "travel-rolling" => "保持当前移动方向上车",
        "travel-ready-again" => "已确认火神技能恢复，重新评估剩余路程",
        "travel-icon-unknown" => "未确认上车图标或方向，继续普通移动",
        "travel-approach" => "即将到达停靠点，结束骑行",
        "travel-offline" => "骑行持续偏离路线，恢复普通移动",
        "travel-ended" => "骑行已结束或无法继续确认",
        "travel-launch" => "已在飞行段执行摩托冲刺起跳",
        "travel-air-retry" => "尚未确认滑翔，已在空中补跳",
        "travel-jet" => "已连续识别摩托喷射提示",
        "travel-air-sprint" => "摩托飞行中间歇冲刺",
        "travel-air-entry" => "已在空中，单按喷射并跳过地面起跳",
        "travel-jet-input" => "喷射提示消失，已间隔单按，等待确认",
        "travel-return" => "已结束赶路，恢复普通移动",
        "travel-restore" => "已切回原角色",
        "travel-flight-confirmed" => "已确认普通滑翔",
        "travel-glide" => "已交回普通飞行控制",
        "launch-trim" => "根据助跑实测方向修正起飞角度",
        "launch-align" => "起飞前对准路线",
        "flight-first-input" => "进入飞行段，已发出首次开翼按键",
        "wall-trim-D" => "贴墙持续受阻，保持攀爬并向右微调",
        "wall-trim-A" => "贴墙持续受阻，保持攀爬并向左微调",
        "flight-wall" => "飞行触墙，向上攀爬",
        "climb-wall" => "已贴墙，向上攀爬",
        "heading-brake" => "偏航，停止并重新确认方向",
        "map-miss" => "小地图定位中断，已暂停移动",
        "arrow-miss" => "朝向识别中断，已暂停移动",
        "hud-miss" => "游戏主界面识别中断，已暂停移动",
        _ when code.StartsWith("resume-", StringComparison.Ordinal) && code.Length is >= 8 and <= 16 &&
            code[7..].All(char.IsAsciiDigit) => $"恢复移动，本段松键 {code[7..]} 毫秒",
        "route-recover" => "偏离路线，已松键并重新定位",
        "air-correct" => "飞行偏离路线，正在调整方向",
        "air-rejoined" => "飞行已回到路线",
        "water-predict" => "小地图水面缺少特征，正在沿线推算位置",
        "water-trim" => "水面航向持续偏离，微调后核对角色箭头",
        "ice-predict" => "小地图冰雪轮廓较浅，正在短时推算位置",
        "water-check" => "已松键，等待连续两帧确认真实位置",
        "route-rejoined" => "已回到路线，继续当前节点",
        "pots-account" => "正在核对盗罐游戏账号",
        "pots-team" => "正在核对单人世界并打开队伍配置",
        "pots-team-list" => "正在队伍列表中查找指定队伍",
        "pots-team-select" => "正在确认预设队伍",
        "pots-team-deploy" => "正在确认指定队伍出战",
        "pots-team-return" => "正在核对切队后返回单人世界",
        "switch-position" => "游戏拒绝切换角色，在原目标点微调站位",
        "pots-avatar-retry" => "重新核对队伍并重试切换角色",
        "strategy-switch" => "已确认路线策略角色出战",
        "pots-avatar" => "正在核对指定出战角色",
        "pots-avatar-activate" => "正在确认指定角色已出战",
        "pots-wait" => "等待联机队员就绪",
        "pots-party" => "正在核对房主并组队",
        "pots-party-ready" => "已确认联机队伍",
        "pots-return" => "正在退出本轮并核对单人世界",
        _ => null
    };

    internal static string? EntryPhase(string value) => value switch
    {
        "等待原神前台窗口" => "capture",
        "正在还原原神窗口" => "window-restore",
        "原神窗口已最小化，等待还原" => "window-iconic",
        "原神窗口尚未获得键盘焦点" => "window-keyboard",
        "已请求原神窗口获得键盘焦点，等待确认" => "window-focus-request",
        "原神窗口未接受键盘焦点请求" => "window-focus-denied",
        "原神没有可安全点击的标题栏或窗口状态已变化，已跳过点击" => "window-caption-skip",
        "原神窗口未接受标题栏点击或响应超时" => "window-caption-denied",
        "已尝试点击原神标题栏，等待确认键盘焦点" => "window-caption-request",
        "尝试点击原神标题栏后已确认键盘焦点" => "window-caption-focused",
        "已发送 Win+D，正在切回原神" => "window-desktop",
        "等待本会话唯一可验证的原神窗口" => "window",
        "请保持原神窗口在前台" => "foreground",
        "等待原神窗口尺寸稳定（16:9）" => "geometry",
        "等待原神窗口画面" => "frame-wait",
        "已收到原神窗口画面" => "frame",
        "尚未识别当前界面，等待画面稳定" => "screen-unknown",
        "已识别开门提示" => "door",
        "已点击进入，等待世界加载" => "door-click",
        "游戏加载中" => "loading",
        _ when value.StartsWith("正在重建窗口采集 · 0x", StringComparison.Ordinal) => "retry-" + value[^8..],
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

    internal const string ProbeFailureKey = "SoulLink.GameAutomation.WorldProbeFailure";

    // The optional code crosses module load contexts. Never echo arbitrary worker text in a ride log.
    internal static string ProbeFailure(Exception error, bool timedOut)
    {
        if (timedOut) return "等待主界面预检结果超时";
        if (error.Data[ProbeFailureKey] is string code && Reason(code) is { } detail) return detail;
        // Legacy executors provide a display message but no structured reason.
        return error.Data["SoulLink.GameAutomation.UserMessage"] switch
        {
            "发车前检查游戏主界面 · 绑定的原神窗口已关闭或不在前台" => "原神窗口已关闭、最小化或不在前台",
            "发车前检查游戏主界面 · BetterGI 仍在运行，未接管游戏" or
            "发车前检查游戏主界面 · BetterGI 已重新启动，停止接管游戏" => Reason("bettergi-running")!,
            "发车前检查游戏主界面 · 当前 Windows 会话缺少 OCR 语言包" => Reason("ocr-unavailable")!,
            _ when error is OperationCanceledException => "检查期间任务授权或会话状态已变化",
            _ => Reason(ErrorCode(error)) ?? "执行器未能完成检查"
        };
    }

    internal static string? Reason(string code) => code switch
    {
        "bettergi-running" => "本会话仍在运行 BetterGI",
        "window-unverified" => "未找到本会话唯一可验证的原神窗口",
        "window-minimized" => "原神窗口仍处于最小化状态，未能还原",
        "window-background" => "原神窗口未能进入前台",
        "window-keyboard" => "原神窗口尚未获得键盘焦点",
        "window-focus-lost" => "检查期间原神窗口失去焦点或已关闭",
        "window-geometry" => "原神窗口尺寸不稳定或不是 16:9",
        "frame-timeout" => "等待原神窗口画面超时",
        "loading-timeout" => "原神黑屏或加载超时，未确认主界面",
        "ocr-unavailable" => "当前 Windows 会话缺少 OCR 语言包",
        "game-missing" => "请打开原神或绑定原神位置",
        "game-path-invalid" => "已绑定的原神位置不可用",
        "guest-restart" => "无法核实本会话唯一的原神实例、绑定路径或退出结果，已停止本次重启",
        "busy" => "执行器不可用或本会话已有任务",
        "capture-failed" => "原神前台窗口画面采集失败",
        "session-unavailable" => "目标账号的登录会话不可用，请核对当前账号与会话连接",
        "worker-exited" => "目标会话工作进程在连接前已退出",
        "worker-not-started" => "目标会话未确认工作进程启动",
        "party-page-stuck" => "管理队伍列表未翻页，请检查游戏窗口和输入",
        "wall-exit" => "脱离墙面后未确认前进，停止持续按键",
        "wall-timeout" => "路线攀爬超时，未确认翻过墙沿",
        "no-progress" => "移动无进展",
        "teleport-locked" => "路线传送锚点未解锁",
        "tp-no-transition" => "已定位在目标附近，未确认加载或足够位移，无法区分关图与传送",
        "tp-unstable" => "已看到传送过渡，落点坐标未连续稳定",
        "tp-target-unseen" => "已回到主界面，未能在目标范围内定位",
        "tp-arrival-timeout" => "等待传送落点验证超时",
        "tp-world-timeout" => "传送后等待游戏主界面超时",
        "map-exited" => "地图已关闭，未观察到传送过渡",
        "map-reacquire" => "执行器多次重定位仍未确认目标锚点",
        "zoom-missed" => "执行器调整后缩放滑块未到目标位置",
        "zoom-unseen" => "执行器未识别到大地图缩放滑块",
        "map-surface" => "未确认大地图已切回地表",
        "map-unstable" => "大地图缩放或地形持续变化",
        "map-unseen" => "大地图被遮挡或无法确认缩放",
        "arrival-unverified" => "已回到主界面，未核实预期落点",
        "arrival-loading" => "触发传送后未等到游戏主界面",
        "transform-not-ready" => "按 T 前未确认小地图位置稳定，已停止附身",
        "transform-unconfirmed" => "按 T 后未检测到持续位移，已停止起跳",
        "transform-unstable" => "按 T 后有位移，但落点未稳定，已停止起跳",
        "transform-position-lost" => "附身时小地图定位中断，已停止后续动作",
        "heading-missing" => "已定位，无法确认小地图角色三角箭头",
        "position-lost" => "小地图定位失败或坐标跳变",
        "motion-stall" => "移动期间定位超时，已松开按键",
        "hall-landing" => "权杖厅落点未稳定，已停止前进",
        "hall-platform" => "权杖厅偏离平台路线，已停止前进",
        "route-reach" => "重新定位后离路线过远，未确认可回线路径",
        "route-unstable" => "回线时无法确认稳定地面与朝向",
        "route-sliding" => "松键后仍在移动，未确认停稳",
        "route-stall" => "回线无进展，已松开按键",
        "route-worse" => "回线后偏移增大，已松开按键",
        "route-repeated" => "反复偏离，三次回线后仍未稳定",
        "rack-entry" => "木架起跳位置或方向未确认",
        "rack-step" => "木架分段起跳未确认，未能登上板面",
        "rack-deep" => "木箱落脚过深，取消第二跳",
        "rack-snow" => "木架下方连续出现积雪，未确认上架",
        "rack-frame" => "木架落点画面不可用，未确认上架",
        "file-route" => "所选路线的格式、动作或地图资源不受支持",
        "file-map" => "请核对传送点、地图层及所需地图分块",
        "file-action" => "路线动作、移动方式或扩展参数尚不支持",
        "file-avatar" => "请核对出战角色与该节点的角色策略",
        "motion-blocked" => "移动后与目标的距离未缩短",
        "fly-blocked" => "起飞时连续攀墙，未能脱离障碍",
        "map-menu-missing" => "无法确认大地图区域菜单或目标入口",
        "map-region-stalled" => "地图拖动未响应，区域列表也没有目标入口",
        "map-region-unknown" => "区域列表没有目标入口，重新定位当前地图失败",
        "pan-stalled" => "连续两次拖动后地图中心没有移动",
        "pan-input" => "重拖时鼠标未到达指定位置",
        "pan-unsafe" => "没有找到能避开图标的地图拖动位置",
        "solo-blocked" => "单人移动重试两次后仍未接近目标",
        "solo-node-limit" => "单人调试未在本节点时限内到达",
        "camera-stall" => "镜头未响应或未对准路线",
        "pot-rejoin" => "无法在同一地图层稳定接回当前路段，已松开按键",
        "world-missing" => "未确认返回原神主界面",
        "stopped-auth" => "当前任务授权复核未通过",
        "stopped-module" => "执行器正在停止",
        "stopped-request" => "调用方取消了任务",
        "meeting-timeout" => "等待队员到达集合点超时",
        "navigation" => "未能核实地图、路线位置或队伍状态",
        "game-account-mismatch" => "当前原神账号与派单账号不符",
        "pot-host-name-mismatch" => "搜索结果与房主昵称截图不符，未申请加入",
        "pot-member-name-mismatch" => "申请人与队员昵称截图不符，未接受申请",
        "pot-roster-mismatch" => "原神队伍与本轮联机名单不符",
        "party-editor-missing" => "未识别原神队伍配置界面",
        "party-list-missing" => "未识别原神队伍列表",
        "party-name-missing" => "未在队伍列表中识别到指定队伍名",
        "party-name-ambiguous" => "队伍列表存在同名队伍",
        "party-selection-unverified" => "未确认选择了指定队伍",
        "party-deploy-unverified" => "未确认指定队伍已出战",
        "party-avatar-missing" => "未在本机队伍栏识别到指定角色",
        "party-avatar-unverified" => "未确认指定角色已出战",
        "disconnected" => "目标会话工作进程已断开",
        "timeout" => "等待超时",
        "stopped" => "任务取消或会话授权撤销",
        "unauthorized" => "未通过目标会话或任务授权核验",
        "file-missing" => "必要文件或资源缺失",
        "invalid-data" => "任务配置、资源或工作进程回执无效",
        "io" => "无法读取文件或与工作进程通信",
        "launch-worker" => "无法启动或连接目标会话工作进程",
        "guest-join-timeout" => "申请加入超时，未确认进入队伍",
        "guest-seat-invalid" => "未确认本次申请对应的队员编号",
        "guest-endpoint-invalid" => "未确认到达占位终点或队伍编号已变化",
        "guest-panel-missing" => "未确认 F2 多人界面，未上报节能占位",
        "guest-release-timeout" => "等待回到单人世界超时",
        "failed" => "当前阶段未能完成",
        _ => null
    };
}

internal static class GuestDispatch
{
    internal const string V1 = "coop-guest-v1";
    internal const string V2 = "coop-guest-v2";
    internal const string Script = "coop-guest-script-v1";
    internal const string RestartScript = "coop-guest-restart-v1";
    internal static string SelectOperation(bool supportsScript, bool supportsRestart, bool restart) =>
        !supportsScript ? V2 : supportsRestart && restart ? RestartScript : Script;
    internal const int MaxScriptBytes = 128 * 1024;
    internal static bool IsJoinObservation(string value) => value is "guest-not-found" or "guest-entry-denied"
        or "guest-name-mismatch" or "guest-join-waiting" or "guest-entered" or "guest-join-timeout";

    internal static bool Accepts(string operation, Job? job) =>
        job is { Seat: >= 2 and <= 4, TestGuest: false, Solo: false, ExitOnly: false, Root: { } root, FileRoute: null, PotRoleImages: null } &&
        (operation is V2 or Script or RestartScript ? root.Length == 0 : operation == V1 && Path.IsPathFullyQualified(root)) &&
        (operation is not (Script or RestartScript) || job is { Routes: [], Members: [], Avatar: "", Host: "", NotifyLaunch: true,
            TeamName: "", Rotation: false, RideEvents: false, ReloginUsed: false, Fight: null, SaveScreenshots: false,
            MavuikaTravel: false, Settings.Length: > 0 and <= 8192 });
}

// Only the reviewed AutoHoeing routes below. The bundled JS has different commands under the same names.
internal static class PotRoutes
{
    internal static readonly string[] GuestGroups = ["2P", "3P", "4P"];
    internal const string LeaveHost = "coop-leave-host-v1";
    internal const string RotationV2 = "pots-rotation-v2";
    internal const string RoleImagesV1 = "pot-role-images-v1";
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
    internal const string SnapshotV2 = "pot-routes-v2";
    internal static bool ReviewedSlRoutes(Dictionary<string, byte[]> routes, string[] selected) =>
        selected.All(id => Hashes.TryGetValue(id, out var hash) &&
            routes.Where(pair => pair.Key.StartsWith(id, StringComparison.Ordinal)).Select(pair => pair.Value)
                .ToArray() is [var bytes] && Convert.ToHexString(SHA256.HashData(bytes)) == hash);
    internal static readonly Dictionary<string, string> LegacyHashes = new()
    {
        ["07"] = "A422A8609922B02E9ABAAABC82582DB595E204392F0DE018429DD6BB4709FDAD",
        ["09"] = "394FAF7E3406DDE371F25EC50654E02FA33C292B33EA14B4DE632A038BD1EE84",
        ["10"] = "8D01C97AA9A15DC1D93E7803A000F9D2657341AEE4FC7A8E62FF5A59DBDD2578",
    };
    public static readonly Dictionary<string, string> Hashes = new()
    {
        ["07"] = "9C9F8DB474186377916ABF3C785011E8E6791C53C4519470E8B97E4C5CD89FF7",
        ["08"] = "B56F5BA063A299478E2D04CB931697EDC8BCC824E75B99815DC4879A1A6AD767",
        ["09"] = "877EF9F922A68B56B95E4EB370081CD1D001D2F9FA658717DADBB5E9B1582B1D",
        ["10"] = "4D2DDA124EC43DF73369C35200AA8A0D9728E4A66AAF1AB1CBE7B4E8206FF6F3",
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

    public static bool Valid(string[] routes) => routes.Length > 0 &&
        Hashes.Keys.Where(routes.Contains).SequenceEqual(routes);

    internal static bool RequiresPeerCheck(Job job, string uid) =>
        uid != job.Self && (job.Self == job.Host ? job.Members.Contains(uid) : uid == job.Host);

    internal static bool ValidUid(string uid) =>
        uid is { Length: 9 or 10 } && uid[0] != '0' && uid.All(char.IsAsciiDigit);

    // Protocol.cs is shared with non-WPF workers. Bound the image before decoding.
    private static bool ValidRoleImage(byte[]? png) => png is { Length: >= 33 and <= 131072 } &&
        png.AsSpan(0, 16).SequenceEqual((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82]) &&
        BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16, 4)) is > 0 and <= 640 &&
        BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20, 4)) is > 0 and <= 256;

    internal static bool ValidJob(Job job)
    {
        if (job.PotRoutesV2 && (!job.Rotation || job.Solo || job.TestGuest || job.ExitOnly || job.FileRoute != null)) return false;
        if (job.PotRoleImages is { } images && (job.Solo || job.TestGuest || job.ExitOnly || job.Members == null ||
            images.Count is < 1 or > 3 || images.Any(p => !RequiresPeerCheck(job, p.Key) || !ValidRoleImage(p.Value)))) return false;
        if (job.ModuleScript != null || job.Fight != null && job.FileRoute == null) return false;
        if (job.MavuikaTravel && (!job.Solo || job.ExitOnly || job.FileRoute != null || job.Rotation)) return false;
        if ((job.RideEvents && (!job.Rotation || job.Solo)) || (job.ReloginUsed && !job.RideEvents)) return false;
        if (job.SaveScreenshots && !job.Solo) return false;
        // Only a local solo run may omit its UID. A queued seat also validates Self before the solo shape check.
        if ((!job.Solo || job.TestGuest || job.Rotation || job.ExitOnly || job.Self != "") && !ValidUid(job.Self)) return false;
        if (job.Seat != 0 || job.Root != "" || job.Settings != "" || job.NotifyLaunch) return false;
        if (job.FileRoute != null)
            return job.FileRoute.Length is > 0 and <= Job.FileLimit && job.Routes is ["BGI"] && job.Solo &&
                !job.TestGuest && !job.ExitOnly && !job.Rotation && job.Members is [] && job.Host == "" &&
                job.Avatar == "" && job.TeamName == "";
        if (job.ExitOnly && !job.TestGuest || job.TestGuest && job.Rotation) return false;
        if (job.TestGuest) return job.Solo && (job.ExitOnly ? job.Routes.Length == 0 :
            job.Routes.Length > 0 && GuestGroups.Where(job.Routes.Contains).SequenceEqual(job.Routes)) &&
            job.Members.Length == 0 && job.Host == "" && job.Avatar == "";
        if (!Valid(job.Routes) || (job.Avatar != "" && !ValidName(job.Avatar)) ||
            (job.TeamName != "" && !ValidName(job.TeamName))) return false;
        if (job.Solo) return job.Members.Length == 0 && job.Host == "";
        return (job.Rotation ? job.Members.Length is >= 2 and <= 4 : job.Members.Length == 4) && job.Members.All(ValidUid) &&
            job.Members.Contains(job.Host) && job.Members.Contains(job.Self) &&
            job.Members.Distinct().Count() == job.Members.Length;
    }

    internal static bool ValidQueue(IReadOnlyDictionary<string, Job> jobs) =>
        jobs.Count is >= 1 and <= 4 && jobs.Values.Select(j => j.Self).Distinct().Count() == jobs.Count &&
        jobs.All(p => !string.IsNullOrWhiteSpace(p.Key) && !p.Value.Solo && !p.Value.TestGuest &&
            ValidUid(p.Value.Self) && p.Value.GamePath == null && ValidJob(p.Value with { Solo = true }) && Valid(p.Value.Routes) &&
            p.Value.Routes.SequenceEqual(jobs.Values.First().Routes));

    internal static bool HasKazuha(IEnumerable<Job> jobs) =>
        jobs.Any(j => !string.IsNullOrWhiteSpace(j.Avatar) && AvatarKey(j.Avatar) == "万叶");

    internal static bool ValidGroup(IReadOnlyDictionary<string, Job> jobs)
    {
        if (jobs.Count is < 1 or > 4 || jobs.Any(p => string.IsNullOrWhiteSpace(p.Key) || !ValidJob(p.Value))) return false;
        var first = jobs.Values.First();
        if (jobs.Values.Any(j => j.Rotation)) return false;
        if (first.Solo) return jobs.Count == 1;
        if (!HasKazuha(jobs.Values)) return false;
        var ids = jobs.Values.Select(j => j.Self).ToHashSet();
        return ids.Count == jobs.Count && jobs.Values.All(j => !j.Solo && j.Host == first.Host &&
            j.Routes.SequenceEqual(first.Routes) && ids.SetEquals(j.Members));
    }
}

// Framed messages bound peer memory even on premature EOF or an invalid length.
internal static class Wire
{
    // Only host-to-worker jobs carry a bounded base64 snapshot. Keep the small
    // control and compute frame limits in both directions.
    private static int Limit<T>() => typeof(T) == typeof(Job) ? 6 * 1024 * 1024 : 65536;
    public static async Task Write<T>(Stream pipe, T message, CancellationToken ct)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        if (body.Length > Limit<T>()) throw new InvalidDataException();
        await pipe.WriteAsync(BitConverter.GetBytes(body.Length), ct);
        await pipe.WriteAsync(body, ct);
        await pipe.FlushAsync(ct);
    }

    public static async Task<T> Read<T>(Stream pipe, CancellationToken ct) where T : class
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, ct);
        int n = BitConverter.ToInt32(header);
        if (n <= 0 || n > Limit<T>()) throw new InvalidDataException("无效工作进程消息。");
        var body = new byte[n];
        await pipe.ReadExactlyAsync(body, ct);
        return JsonSerializer.Deserialize<T>(body) ?? throw new InvalidDataException();
    }
}
