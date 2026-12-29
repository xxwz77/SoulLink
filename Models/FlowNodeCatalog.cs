using System;
using System.Collections.Generic;
using System.Linq;

namespace SoulLink.Models
{
    public sealed class FlowNodeDef
    {
        public FlowNodeType Type { get; init; }
        public FlowNodeKind Kind { get; init; }
        public string Title { get; init; } = "";
        public string Desc { get; init; } = "";
        public string Glyph { get; init; } = "\uE8B7";
        public List<FlowParamDef> Params { get; init; } = new();
        internal (string ModuleId, string ActionId)? ModuleAction { get; init; }
        internal string? ModuleCategory { get; init; }
        internal string? ModuleChoiceLabel { get; init; }

        internal bool Matches(FlowNode node) => Type == node.Type && ModuleAction == node.ModuleAction;

        internal void Apply(FlowNode node)
        {
            node.Type = Type;
            node.Params = Params.ToDictionary(field => field.Key, field => field.Default);
            if (ModuleAction is not { } binding) return;
            node.Set(FlowNodeCatalog.ModuleIdKey, binding.ModuleId);
            node.Set(FlowNodeCatalog.ModuleActionIdKey, binding.ActionId);
            node.Set(FlowNodeCatalog.ModuleActionTitleKey, Title);
            if (ModuleChoiceLabel != null) node.Set(FlowNodeCatalog.ModuleChoiceKey, "");
        }
    }
    public enum FlowParamKind
    {
        Text = 0, Number = 1, Bool = 2, ActionPicker = 3, UserPicker = 4,
        OneDragonPicker = 5, ScriptGroupPicker = 6, Select = 7, FilePath = 8, ProcessName = 9,
        /// <summary>
        /// 按键捕获：不是让用户**手打** "Ctrl+A" 这种字面量，
        /// 而是直接**按下真实按键**，把组合键录进来。
        ///
        /// ★ 2.17.34：用户原话"按键录入不应该是文本框，用户按什么键就是什么键，
        ///   也可以组合键录入，这样才对"。
        ///   原来是个普通 TextBox，用户必须知道格式（F12 / CTRL+A）才能用，
        ///   拼错一个字母就静默失败 —— 根本不能算"录入"。
        /// </summary>
        KeyCapture = 10,
        /// <summary>
        /// 图片点选坐标：选一张截图 → 在图上点位置 → 存**归一化比例**，
        /// 运行时按目标账号的实际分辨率换算成像素坐标。
        /// 避免用户去猜 "960x540" 这种数字。
        /// </summary>
        CursorPick = 11, WeekDays = 12, BgiQueueMode = 13, NotificationChannels = 14
    }
    public sealed class FlowParamDef
    {
        public string Key { get; init; } = ""; public string Label { get; init; } = "";
        public FlowParamKind Kind { get; init; } = FlowParamKind.Text;
        public string Default { get; init; } = ""; public string Hint { get; init; } = "";
        public bool Required { get; init; } = true;
        public List<string> Options { get; init; } = new();
    }

    /// <summary>所有触点与 OUT 的唯一目录。旧 Trig 别名指向同一数据源，不产生重复菜单。</summary>
    public static class FlowNodeCatalog
    {
        internal const string MainPlanPrefix = "coop-main-online-";
        internal const string AlternatePlanPrefix = "coop-alt-online-";
        internal static bool IsSystemCommand(FlowNodeType type) => type is FlowNodeType.ActShell or FlowNodeType.ActPowerOptions;
        internal static bool DesktopOnly(FlowNodeType type) => type == FlowNodeType.ActModuleAction || IsSystemCommand(type);

        internal static (string Key, string Message)? CommandIssue(FlowNode node)
        {
            if (Get(node.Type) == null) return ("", "当前构建未提供此动作。");
            if (node.Kind != FlowNodeKind.Action) return ("", "请从动作列表重新添加此节点。");
            if (node.Type == FlowNodeType.ActPowerOptions)
                return node.Get("power") is "shutdown" or "restart" ? null : ("power", "请选择关机或重启。");
            string mode = node.Get("shellMode", "powershell");
            if (node.Type != FlowNodeType.ActShell || mode is not ("powershell" or "cmd" or "bat" or "file"))
                return ("shellMode", "请选择 Shell 类型。");
            if (mode == "file")
            {
                string path = node.Get("path").Trim().Trim('"');
                if (!System.IO.Path.IsPathFullyQualified(path) || !path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                    return ("path", "请选择本机 .bat 文件的完整路径。");
                return null;
            }
            string command = node.Get("command");
            if (string.IsNullOrWhiteSpace(command) || command.Contains('\0'))
                return ("command", "请填写有效的命令或脚本。");
            if (mode == "cmd" && command.Trim().IndexOfAny(['\r', '\n']) >= 0)
                return ("command", "CMD 仅执行单行命令，多行请改选 BAT 脚本。");
            return null;
        }

        internal static bool PlanOnly(FlowNodeType type) => type is FlowNodeType.CondBgiTaskCompleted
            or FlowNodeType.CondCoopLogAfterBulk or FlowNodeType.CondCoopHostFinished or FlowNodeType.CondCoopHostFailed
            or FlowNodeType.ActCoopFinish;

        internal static bool BoundPlan(AutomationFlow flow) =>
            flow.Id.StartsWith(MainPlanPrefix, StringComparison.Ordinal) ||
            flow.Id.StartsWith(AlternatePlanPrefix, StringComparison.Ordinal) ||
            flow.Nodes.Any(PlanMarker);

        internal static bool PlanMarker(FlowNode n) => PlanOnly(n.Type) ||
            n.Params?.ContainsKey("coopJoinWhen") == true || n.Params?.ContainsKey("coopRequeue") == true;

        public const string BgiQueueHint = "茶包版切换任务时保持 BGI 运行。此方式会干扰茶包助手运行。联机前等待时请勿使用。";
        internal const string LaunchModeKey = "launchMode";
        internal const string LaunchModeChildProcess = "ChildProcess";
        internal const string LaunchModeExplorer = "Explorer";
        internal const string LaunchModeHiddenBat = "HiddenBat";
        internal const string WorkingDirectoryKey = "workingDirectory";
        internal const string BgiQueueModeKey = "bgiQueueMode";
        internal const string BgiQueueResumeKey = "bgiQueueResumeAfterPreempt";
        internal const string BgiQueueOff = "Off";
        internal const string BgiQueueNormal = "Queue";
        internal const string BgiQueuePreempt = "Preempt";
        internal const string BgiQueueAfterGroup = "AfterGroup";
        internal const string NotificationChannelsKey = "channels";
        internal const string NotificationScreenshotKey = "sendScreenshot";
        internal const string NotificationRawLogKey = "sendRawLog";
        internal const string RecordingFolder = @"capture\录制回放";
        internal const string RecordingPathTemplate = RecordingFolder + @"\{用户名[-昵称]}\{时间-编号[-标签]}\replay.mp4";
        internal const string ContinuousRecordingFolder = @"capture\持续录制";
        internal const string ContinuousRecordingPathTemplate = ContinuousRecordingFolder + @"\{用户名[-昵称]}\{时间-编号-名称}\recording.mp4";
        internal const string RecordingSetup = "请先在「RDP 设置 → 屏幕录制与网页远控」为目标账号勾选「屏幕录制」。";
        internal static bool IsRecording(FlowNodeType type) => type is FlowNodeType.ActSaveRecording
            or FlowNodeType.ActStartRecording or FlowNodeType.ActStopRecording;

        // 仅查看旧节点不迁移参数。没有显式 seconds 的早期节点也按原默认值执行。
        internal static bool LegacyReplay(FlowNode node) => node.Type == FlowNodeType.ActSaveRecording &&
            node.Params?.ContainsKey("beforeSeconds") != true && node.Params?.ContainsKey("afterSeconds") != true;

        internal static (int Before, int After) ReplayWindow(FlowNode node)
        {
            if (!LegacyReplay(node)) return (node.GetInt("beforeSeconds", 0), node.GetInt("afterSeconds", 0));
            int seconds = node.GetInt("seconds", 10);
            return (seconds, seconds);
        }

        internal static (string Field, string Message)? RecordingIssue(FlowNode node, int keepSeconds)
        {
            int keep = Math.Clamp(keepSeconds, 5, 600);
            bool Outside(string key, int low, int high, string fallback) =>
                !int.TryParse(node.Get(key, fallback), out int value) || value < low || value > high;
            bool InvalidFlag(string key) => node.Get(key, "true").ToLowerInvariant() is not ("0" or "1" or "true" or "false");
            switch (node.Type)
            {
                case FlowNodeType.ActSaveRecording:
                    if (LegacyReplay(node))
                    {
                        // 旧版会在执行时按当时的保留时长裁剪，降低缓存上限后仍可运行。
                        if (node.Get("seconds").Length > 0 && Outside("seconds", 0, int.MaxValue, "10"))
                            return ("seconds", "前后时长应为非负整数。");
                        break;
                    }
                    if (Outside("beforeSeconds", 0, keep, "0")) return ("beforeSeconds", $"回放前段请填 0 到 {keep} 秒，0 表示全部缓存。");
                    if (Outside("afterSeconds", 0, 600, "0")) return ("afterSeconds", "回放后段请填 0 到 600 秒。");
                    break;
                case FlowNodeType.ActStartRecording:
                    if (Outside("beforeSeconds", 0, keep, "5")) return ("beforeSeconds", $"预录请填 0 到 {keep} 秒，0 表示不预录。");
                    string mode = node.Get("stopMode", "manual");
                    if (mode is not ("manual" or "timed" or "flow")) return ("stopMode", "请重新选择停止方式。");
                    if (mode == "timed" && Outside("durationSeconds", 1, 86400, "600"))
                        return ("durationSeconds", "定时录制时长请填 1 到 86400 秒。");
                    if (Outside("maxMinutes", 1, 1440, "120")) return ("maxMinutes", "安全上限请填 1 到 1440 分钟。");
                    if (InvalidFlag("saveOnError")) return ("saveOnError", "请重新选择动作报错时是否保存。");
                    break;
                case FlowNodeType.ActStopRecording:
                    if (Outside("delaySeconds", 0, 600, "5")) return ("delaySeconds", "延迟停止请填 0 到 600 秒。");
                    if (InvalidFlag("waitForSave")) return ("waitForSave", "请重新选择是否等待保存。");
                    break;
            }
            return null;
        }
        internal const string ModuleIdKey = "moduleId";
        internal const string ModuleChoiceKey = "moduleChoice";
        internal const string ModuleActionIdKey = "moduleActionId";
        internal const string ModuleActionTitleKey = "moduleActionTitle";

        internal static bool ValidModuleActionId(string? id) =>
            id is { Length: > 0 and <= 64 } && id.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

        internal static bool ValidModuleActionTitle(string? title) =>
            title is { Length: > 0 and <= 64 } && !string.IsNullOrWhiteSpace(title) && !title.Any(char.IsControl);

        internal static string[] ReadNotificationChannels(string value) =>
            value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal).ToArray();

        public static string LastAddError = "";
        private static readonly Dictionary<FlowNodeType, FlowNodeDef> Map = new();
        private static FlowParamDef P(string key,string label,string value="",FlowParamKind kind=FlowParamKind.Text,string hint="",bool required=true,params string[] options)
            => new(){Key=key,Label=label,Default=value,Kind=kind,Hint=hint,Required=required,Options=options.ToList()};
        internal static bool IsBgiAssistantEnabled(string mode) => mode is BgiQueuePreempt or BgiQueueNormal or BgiQueueAfterGroup;
        private static FlowParamDef BgiQueueOption() => P(BgiQueueModeKey, "茶包助手接口",
            BgiQueueOff, FlowParamKind.BgiQueueMode, BgiQueueHint, false, "打断立即执行|Preempt");
        private static FlowParamDef LaunchModeOption() => P(LaunchModeKey, "程序启动方式", LaunchModeChildProcess,
            FlowParamKind.Select, required: false,
            options: ["子进程|" + LaunchModeChildProcess, "资源管理器|" + LaunchModeExplorer, "隐藏 BAT|" + LaunchModeHiddenBat]);

        internal static string ReadLaunchMode(FlowNode node)
        {
            string value = node.Get(LaunchModeKey).Trim();
            if (value.Length == 0 || value.Equals(LaunchModeChildProcess, StringComparison.OrdinalIgnoreCase))
                return LaunchModeChildProcess;
            if (value.Equals(LaunchModeExplorer, StringComparison.OrdinalIgnoreCase)) return LaunchModeExplorer;
            if (value.Equals(LaunchModeHiddenBat, StringComparison.OrdinalIgnoreCase)) return LaunchModeHiddenBat;
            return value;
        }
        private static void D(FlowNodeType type,FlowNodeKind kind,string title,string desc,string glyph="\uE8B7",params FlowParamDef[] ps)
        {
            try
            {
                bool needsUser = type != FlowNodeType.TrigManual && type != FlowNodeType.CondTimeRange
                    && type != FlowNodeType.CondCompare && type != FlowNodeType.CondChoice && type != FlowNodeType.ActEndFlow && type != FlowNodeType.ActDelay;
                var list = ps.ToList();
                if (type == FlowNodeType.ActPowerOptions)
                    list.Insert(0, P("user", "执行身份", "", FlowParamKind.UserPicker, "以所选 Windows 用户的普通权限向本机提交请求。", false));
                else if (needsUser) list.Insert(0,P("user",type == FlowNodeType.ActCoopWaitRoomOffline ? "目标会话" : "目标用户",
                    "",FlowParamKind.UserPicker,"严格作用于所选账号",false));
                Map[type] = new FlowNodeDef { Type=type,Kind=kind,Title=title,Desc=desc,Glyph=glyph,Params=list };
            }
            catch(Exception ex) { LastAddError += type+": "+ex.Message+"\n"; }
        }
        private static void Alias(FlowNodeType oldType, FlowNodeType current) => Map[oldType] = Map[current];

        static FlowNodeCatalog()
        {
            D(FlowNodeType.TrigSchedule, FlowNodeKind.Condition, "定时·时刻",
                "在计划日期到达时刻后触发一次，可设置递增延时与复位周期", "\uE823",
                P("recurrence", "重复周期", "daily", FlowParamKind.Select, "", true,
                    "每天|daily", "每周|weekly", "每月|monthly", "每年|yearly", "每隔 N 天|intervalDays", "仅一次|once"),
                P("weekDays", "运行星期", "", FlowParamKind.WeekDays, "可选择多个星期", false),
                P("month", "月份", "1", FlowParamKind.Number, "1–12", false),
                P("dayOfMonth", "日期（每月几号）", "1", FlowParamKind.Number, "当月没有该日期时跳过", false),
                P("startDate", "起始日期", "", hint: "yyyy-MM-dd", required: false),
                P("intervalDays", "间隔（天）", "1", FlowParamKind.Number, "从起始日期开始计算", false),
                P("time", "时刻", "04:00:00", hint: "HH:mm:ss（精确到秒）"),
                P("stepSeconds", "下次执行延时（秒）", "0", FlowParamKind.Number,
                  "每触发一次，下次时刻往后推这么多秒；0=固定时刻", false),
                P("resetAfter", "复位周期（次）", "0", FlowParamKind.Number,
                  "递增多少次后回到初始时刻；0=永不复位", false),
                P("catchUpHours", "当日补跑窗口（小时）", "0", FlowParamKind.Number,
                  "错过预定时间后，可在设定的小时数内补跑，最晚到当天午夜。\n0 小时（默认）：错过即跳过。\n24 小时：当天午夜前均可补跑。", false),
                P("catchUpSeconds", "补跑窗口（秒）", "", FlowParamKind.Number,
                  "错过预定时间后，可在设定的秒数内补跑，窗口可以跨午夜。0 秒：错过即跳过。", false));
            D(FlowNodeType.TrigInterval,FlowNodeKind.Condition,"定时·间隔","每到间隔时满足一次，随后恢复不满足","\uE916",P("intervalSeconds","间隔秒","600",FlowParamKind.Number));
            D(FlowNodeType.TrigSessionOnline,FlowNodeKind.Condition,"会话在线","目标账号的会话当前在线","\uE7EE");
            D(FlowNodeType.TrigManual,FlowNodeKind.Condition,"手动","点击「立即运行」触发一次，等待期间保持到本轮结束","\uE768");
            D(FlowNodeType.TrigLogMatch,FlowNodeKind.Condition,"日志匹配","只匹配窗口内的新日志；提交动作后，同一段日志不会再触发。","\uE8A5",
                P("pattern","匹配内容"),P("isRegex","按正则匹配","false",FlowParamKind.Bool),P("withinSeconds","最近多少秒","10",FlowParamKind.Number,"仅匹配此时间内的新日志，执行失败也需要等待下一段匹配日志。"),
                P("level","只匹配级别","",FlowParamKind.Select,"",false,"全部|","INF|INF","WRN|WRN","ERR|ERR"));
            D(FlowNodeType.TrigBgiIdle,FlowNodeKind.Condition,"BGI 空闲","BGI 在运行且日志持续 N 秒未更新","\uE916",P("idleSeconds","空闲秒数","300",FlowParamKind.Number));
            D(FlowNodeType.CondBgiRunning,FlowNodeKind.Condition,"BGI 是否运行","检查目标账号 BGI 进程状态","\uE916",P("expect","期望在运行","true",FlowParamKind.Bool));
            D(FlowNodeType.CondBgiActive,FlowNodeKind.Condition,"BGI 日志活跃","BGI 日志最近 N 秒有更新","\uE916",P("withinSeconds","最近多少秒","120",FlowParamKind.Number));
            D(FlowNodeType.CondScriptGroupState,FlowNodeKind.Condition,"配置组状态","核对目标账号最近一次运行；缺少可确认记录时判定不可用","\uE8B7",
                P("group","配置组名","",FlowParamKind.ScriptGroupPicker),P("expect","期望状态","finished",FlowParamKind.Select,"" ,true,"今日未运行|never","执行中|running","已完成|finished","失败或被取消|failed"));
            D(FlowNodeType.CondDogfoodRoute,FlowNodeKind.Condition,"狗粮收尾路线","严格按目标账号、本流程所选业务日的记录；未知不等于 B","\uE8B7",P("expectA","期望是 A（走联机）","false",FlowParamKind.Bool,"不勾=期望 B"));
            D(FlowNodeType.CondBgiTaskCompleted,FlowNodeKind.Condition,"确认本次 BetterGI 任务完成","等待刚启动的配置组或一条龙正常结束","\uE8B7");
            D(FlowNodeType.CondCoopLogAfterBulk,FlowNodeKind.Condition,"批发完成后的日志","匹配单人狗粮批发确认完成后新出现的日志","\uE8A5",P("pattern","匹配内容"));
            D(FlowNodeType.CondCoopHostFinished,FlowNodeKind.Condition,"确认本车联机完成","等待本轮大号正常跑完联机狗粮并确认下线","\uE8B7");
            D(FlowNodeType.CondCoopHostFailed,FlowNodeKind.Condition,"确认本车炸车","等待本轮大号车次的炸车结果及下线确认","\uE7BA");
            D(FlowNodeType.CondGenshinRunning,FlowNodeKind.Condition,"原神是否运行","按目标账号会话检查 YuanShen.exe","\uE7FC",P("expect","期望在运行","true",FlowParamKind.Bool));
            D(FlowNodeType.CondTimeRange,FlowNodeKind.Condition,"时间段","本地时间在范围内，支持跨零点；端点包含","\uE823",P("from","开始（HH:mm）","00:00"),P("to","结束（HH:mm）","23:59"));
            D(FlowNodeType.CondLogContains,FlowNodeKind.Condition,"日志包含","按每条日志的真实时间戳判断时间窗","\uE8A5",
                P("pattern","匹配内容"),P("isRegex","按正则匹配","false",FlowParamKind.Bool),P("withinSeconds","最近多少秒","120",FlowParamKind.Number),
                P("level","只匹配级别","",FlowParamKind.Select,"",false,"全部|","INF|INF","WRN|WRN","ERR|ERR"));
            D(FlowNodeType.CondLogMissing,FlowNodeKind.Condition,"日志缺失","仅有可用日志时判断时间窗内未出现；无数据/坏正则不冒称缺失","\uE8A5",
                P("pattern","匹配内容"),P("isRegex","按正则匹配","false",FlowParamKind.Bool),P("withinSeconds","最近多少秒","120",FlowParamKind.Number));
            D(FlowNodeType.CondLogHasError,FlowNodeKind.Condition,"日志有报错","逐行判断时间窗内 ERR / 失败 / 异常，而不是仅看文件更新时间","\uE7BA",P("withinSeconds","最近多少秒","300",FlowParamKind.Number));
            D(FlowNodeType.CondLastResult,FlowNodeKind.Condition,"上一步结果","读取紧邻上游动作的执行结果；没有结果则不满足","\uE9D5",P("expect","期望结果","ok",FlowParamKind.Select,"",true,"成功|ok","失败|fail","已完成（不限成败）|any"));
            D(FlowNodeType.CondProcessExists,FlowNodeKind.Condition,"进程检查","严格检查目标用户，不会拿其它账号的进程冒充","\uE9D9",
                P("process","进程名"),P("expect","期望","存在",FlowParamKind.Select,"",true,"存在|存在","不存在|不存在"));
            D(FlowNodeType.CondBgiLiveState,FlowNodeKind.Condition,"BGI 活跃状态","按进程和日志心跳区分运行/空闲/停止；不是任务完成判断","\uE916",
                P("expect","期望状态","running",FlowParamKind.Select,"",true,"有日志心跳|running","进程在但空闲|idle","没进程|stopped"),P("idleMinutes","空闲阈值（分钟）","5",FlowParamKind.Number));
            D(FlowNodeType.CondSessionState,FlowNodeKind.Condition,"会话连接状态","在线、断开、无会话","\uE7EE",P("expect","期望状态","active",FlowParamKind.Select,"",true,"在线|active","离线|disc","没有会话|none"));
            D(FlowNodeType.CondWindowForeground,FlowNodeKind.Condition,"窗口在前台","通过目标账号投送通道读取前台窗口","\uE7FC",P("title","窗口标题包含（可空）","",hint:"留空=任意前台窗口",required:false));
            D(FlowNodeType.CondChoice,FlowNodeKind.Condition,"选择分支","连接多个出口时只执行其中满足的一路","\uE8CB");
            D(FlowNodeType.CondCompare,FlowNodeKind.Condition,"数值比较","时间统一为分钟；耗时统一为秒，不允许混比","\uE8EF",
                P("left","左值","now",FlowParamKind.Select,"",true,"当前时刻|now","上次耗时(秒)|lastElapsed"),P("op","比较方式",">",FlowParamKind.Select,"",true,"大于|>","大于等于|>=","小于|<","小于等于|<=","等于|==","不等于|!="),P("right","右值","04:00",hint:"时刻 HH:mm 或数字"));
            // 旧枚举别名只读取数据；菜单与执行共用当前触点定义。
            Alias(FlowNodeType.TrigScriptGroup,FlowNodeType.CondScriptGroupState);
            Alias(FlowNodeType.TrigDogfoodRoute,FlowNodeType.CondDogfoodRoute);

            D(FlowNodeType.ActRunAction,FlowNodeKind.Action,"执行快捷动作","执行目标账号下已保存的快捷动作","\uE768",P("actionId","选择动作","",FlowParamKind.ActionPicker));
            D(FlowNodeType.ActStopBgi,FlowNodeKind.Action,"停止 BGI","优先目标账号停止热键；超时可能结束目标 BGI 进程","\uE71A");
            D(FlowNodeType.ActStartBgi,FlowNodeKind.Action,"启动 BGI","在目标会话启动 BetterGI 并确认前台窗口","\uE768",
                P("args","启动参数","",required:false), LaunchModeOption());
            D(FlowNodeType.ActStartOneDragon,FlowNodeKind.Action,"执行一条龙","按所选通道提交一条龙","\uE8FD",
                P("name","一条龙名称","",FlowParamKind.OneDragonPicker,"勾选茶包助手接口时请选择具体方案。",false), BgiQueueOption(), LaunchModeOption());
            D(FlowNodeType.ActStartGroups,FlowNodeKind.Action,"执行配置组","按所选通道提交配置组","\uE8FD",
                P("groups","配置组名","",FlowParamKind.ScriptGroupPicker,"从当前账号的 BGI 配置组中选择"), BgiQueueOption(), LaunchModeOption());
            D(FlowNodeType.ActCloseGenshin,FlowNodeKind.Action,"关闭原神","关闭目标会话的 YuanShen.exe","\uE711");
            // ★★ 2.17.37：坐标改为"选一张截图 → 图上点选 → 按目标分辨率自动换算" ★★
            //
            //   用户原话："鼠标xy，有点不方便，可以选择一张图片，在图片选择点击位置，
            //   然后根据目标账号分辨率，自动计算出坐标。比如选择一张游戏截图，可以算出坐标。"
            //
            //   存储方式：
            //     image   —— 参照图路径（可为空；空则用旧的手填 x/y）
            //     pickX/pickY —— 在参照图上点的位置，**归一化到 0~1**
            //                    （存比例而不是像素：换一张同比例截图、或目标分辨率变了，
            //                      坐标仍然对得上，这是"自动计算"的关键）
            //     x/y     —— 旧字段保留：归一化坐标 × 目标分辨率 后写回，便于其它地方读取
            //   CursorPick 是新的参数类型，只负责图片点选 + 换算预览。
            D(FlowNodeType.ActMouseClick, FlowNodeKind.Action, "鼠标点击", "选一张截图，在图上点一下要点的位置；运行时按目标分辨率换算", "\uE8B0",
                P("image", "参照截图", "", FlowParamKind.CursorPick, "选一张该账号当前画面的截图，然后在图上点要点击的位置"),
                P("x", "X", "960", FlowParamKind.Number, "由上图自动换算；也可手动微调", false),
                P("y", "Y", "540", FlowParamKind.Number, "由上图自动换算；也可手动微调", false),
                P("button", "按键", "left", FlowParamKind.Select, "", true, "左键|left", "右键|right", "中键|middle"),
                P("count", "点击次数", "1", FlowParamKind.Number));
            D(FlowNodeType.ActMouseMove, FlowNodeKind.Action, "鼠标移动", "选一张截图，在图上点一下要移动到的位置", "\uE8B0",
                P("image", "参照截图", "", FlowParamKind.CursorPick, "选一张该账号当前画面的截图，然后在图上点位置"),
                P("x", "X", "960", FlowParamKind.Number, "由上图自动换算；也可手动微调", false),
                P("y", "Y", "540", FlowParamKind.Number, "由上图自动换算；也可手动微调", false));
            D(FlowNodeType.ActKeyPress, FlowNodeKind.Action, "模拟按键", "点一下输入框，然后直接按下要发送的按键（支持组合键）", "\uE765",
                P("keys", "按键", "", FlowParamKind.KeyCapture, "点一下输入框再按键；组合键直接一起按"),
                P("times", "次数", "1", FlowParamKind.Number));
            D(FlowNodeType.ActMouseWheel,FlowNodeKind.Action,"鼠标滚轮","正数上滚，负数下滚","\uE8B0",P("delta","滚动量","120",FlowParamKind.Number));
            D(FlowNodeType.ActLaunchProcess,FlowNodeKind.Action,"打开程序或脚本","在目标 Windows 会话提交启动请求","\uE768",
                P("path","程序或脚本","",FlowParamKind.FilePath,"选择 EXE、BAT、CMD，也可填写 cmd、powershell 或其他解释器的完整路径。"),
                P("args","启动参数","",required:false),
                P(WorkingDirectoryKey,"工作目录（可选）","",hint:"留空时使用程序或脚本所在的文件夹。",required:false), LaunchModeOption());
            // Only hosts enforcing local-only access on both editing paths can expose these actions.
            if (SoulLink.Services.DesktopCommandScope.Ready)
            {
                D(FlowNodeType.ActShell, FlowNodeKind.Action, "Shell", "在目标会话执行 PowerShell、CMD 或 BAT，按退出码判断结果", "\uE756",
                    P("shellMode", "命令类型", "powershell", FlowParamKind.Select, "", true,
                        "PowerShell|powershell", "CMD 单行命令|cmd", "BAT 多行脚本|bat", "BAT 文件|file"),
                    P("command", "命令或脚本", "", hint:"以普通权限执行，退出码 0 表示成功。命令随流程保存，请勿填写密码或令牌。", required:false),
                    P("path", "BAT 文件", "", FlowParamKind.FilePath, "请选择目标用户可访问的本机 .bat 文件。", false),
                    P(WorkingDirectoryKey, "工作目录（可选）", "", hint:"留空时使用目标用户目录，BAT 文件使用脚本所在目录。", required:false));
                D(FlowNodeType.ActPowerOptions, FlowNodeKind.Action, "电源选项", "关闭或重启整台电脑，影响所有登录用户", "\uE7E8",
                    P("power", "电源操作", "", FlowParamKind.Select,
                        "执行时立即请求整台电脑关机或重启，所有用户和远程会话都会受影响。请先保存工作。", false,
                        "请选择操作|", "关机|shutdown", "重启|restart"));
            }
            D(FlowNodeType.ActKillProcess,FlowNodeKind.Action,"关闭进程","只操作目标账号；不存在目标进程属于幂等成功","\uE711",P("process","进程名","",FlowParamKind.ProcessName),P("force","强制结束","true",FlowParamKind.Bool));
            D(FlowNodeType.ActJoinRoom,FlowNodeKind.Action,"上线房间","调用房间服务；成功以服务端响应为准","\uE8FA",P("code","房间码"));
            D(FlowNodeType.ActCoopWaitRoomJoin,FlowNodeKind.Action,"上线联机狗粮","让所选角色上线候车，以联机大厅回执为准",
                "\uE8FA",P("role","候车角色","",FlowParamKind.Select,"按目标 Windows 账号匹配已绑定的候车角色",false,
                    "自动匹配唯一角色|","大号|main","小号|alternate"));
            D(FlowNodeType.ActCoopWaitRoomOffline,FlowNodeKind.Action,"联机狗粮 · 指定会话下线","只退出候车，保留 Windows 会话和已发车的席位",
                "\uE711",P("role","候车角色","auto",FlowParamKind.Select,"按目标会话绑定的角色退出候车，不关闭游戏或注销会话。",false,
                    "自动匹配唯一角色|auto","大号|main","小号|alternate"));
            D(FlowNodeType.ActCoopFinish,FlowNodeKind.Action,"完成本轮","结束当前联机安排，无需启动后续任务","\uE73E");
            D(FlowNodeType.ActDelay,FlowNodeKind.Action,"等待","条件满足后开始等待，到时继续；条件中断则重新计时","\uE916",P("seconds","秒数","10",FlowParamKind.Number));
            // 截图和录像。实际保存目录以代理回执为准。
            D(FlowNodeType.ActScreenshot, FlowNodeKind.Action, "截图",
                "触发即截取目标会话当前画面，存进「录制回放」目录",
                "\uE722",
                P("trigger", "触发标签", "", hint: "拼在文件夹名末尾，留空则只写时间", required: false));
            D(FlowNodeType.ActSendQqScreenshot, FlowNodeKind.Action, "发送 QQ 截图",
                "截取目标会话画面，发送给此会话已配置的 QQ 截图接收人", "\uE722");
            D(FlowNodeType.ActSendThirdPartyNotification, FlowNodeKind.Action, "发送第三方通知",
                "将目标会话的截图、BGI 日志原文或两者发送到所选渠道", "\uE715",
                P(NotificationChannelsKey, "通知渠道", "", FlowParamKind.NotificationChannels,
                    "可多选。在模块仓库启用相应通讯模块后即可选择。"),
                P(NotificationScreenshotKey, "会话截图", "false", FlowParamKind.Bool,
                    "支持截图的渠道可接收目标会话画面。", false),
                P(NotificationRawLogKey, "BGI 日志原文", "true", FlowParamKind.Bool,
                    "有日志触发器时发送命中的原文。手动、定时、状态或其他触发方式发送目标会话在本次触发时刻的同秒日志原文。", false));

            D(FlowNodeType.ActSaveRecording, FlowNodeKind.Action, "保存回放",
                "从循环缓存保存最近录像到 " + RecordingFolder + "，也可补录触发后的画面",
                "\uE714",
                P("beforeSeconds", "触发前（秒）", "0", FlowParamKind.Number, "0 表示保存全部缓存。"),
                P("afterSeconds", "触发后（秒）", "0", FlowParamKind.Number, "0 到 600 秒。填 0 立即保存，不再补录。"),
                P("trigger", "文件名标签（可选）", "", hint: "标签只用于命名。可连接「手动」后点「立即运行」，也可接定时或日志条件。", required: false));
            D(FlowNodeType.ActStartRecording, FlowNodeKind.Action, "开始录制",
                "开始持续录制，按停止方式结束并保存", "\uE714",
                P("name", "录制名称", "自动录制"),
                P("beforeSeconds", "预录（秒）", "5", FlowParamKind.Number, "从缓存补入之前的画面，填 0 不预录。"),
                P("stopMode", "停止方式", "manual", FlowParamKind.Select,
                    options: ["由「停止录制」节点结束|manual", "定时结束|timed", "所在分支本轮完成时结束|flow"]),
                P("durationSeconds", "定时录制时长（秒）", "600", FlowParamKind.Number, "1 到 86400 秒，仍受安全上限限制。"),
                P("maxMinutes", "安全上限（分钟）", "120", FlowParamKind.Number, "1 到 1440 分钟。到达上限或磁盘可用空间低于 5 GiB 时强制停止并尝试保存。"),
                P("saveOnError", "动作报错时停止并保存", "true", FlowParamKind.Bool, "取消勾选后仍按原停止方式结束。"));
            D(FlowNodeType.ActStopRecording, FlowNodeKind.Action, "停止录制",
                "只能停止本流程为同一目标用户启动的持续录制", "\uE71A",
                P("delaySeconds", "延迟停止（秒）", "5", FlowParamKind.Number, "再录 0 到 600 秒。填 0 立即停止。"),
                P("waitForSave", "等待保存完成再继续", "true", FlowParamKind.Bool, "只能与同一流程、同一目标用户的「开始录制」配对。"));

            // ── 3.3.49：会话操作执行器 ──────────────────────────────
            D(FlowNodeType.ActSessionLogin, FlowNodeKind.Action, "登录会话",
                "用保存的凭据经 RDP 建立/恢复目标账号会话；无会话或断开都会尝试", "\uE7EE",
                P("waitSeconds", "等待上线（秒）", "0", FlowParamKind.Number, "登录后最多等这么久确认会话上线；0=不等待", false));
            D(FlowNodeType.ActSessionLogoff, FlowNodeKind.Action, "注销会话",
                "注销目标账号会话并关闭其中所有程序（不可恢复）", "\uE711");
            D(FlowNodeType.ActSessionReconnect, FlowNodeKind.Action, "重连会话",
                "连接/恢复目标账号的 RDP 画面", "\uE768");

            D(FlowNodeType.ActModuleAction, FlowNodeKind.Action, "桌面模块动作",
                "由已启用的桌面模块执行", "\uE8F1");
            D(FlowNodeType.ActEndFlow,FlowNodeKind.Terminate,"每天完成","到达后当天停止扫描；到本节点日界自动重置。属性里可手动切换今天是否运行","\uE71A");
        }
        // 旧版下线节点没有 role 或留空，只允许匹配小号。新节点显式保存 auto。
        internal static string ReadCoopRole(FlowNode node) =>
            node.Get("role") is { Length: > 0 } role ? role :
                node.Type == FlowNodeType.ActCoopWaitRoomOffline ? "alternate" : "";

        public static FlowNodeDef? Get(FlowNodeType t) => Map.TryGetValue(t,out var d) ? d : null;
        public static string TitleOf(FlowNodeType t) => Get(t)?.Title ?? t.ToString();
        public static string GlyphOf(FlowNodeType t) => Get(t)?.Glyph ?? "\uE8B7";
        public static readonly FlowParamDef TargetUserParam = P("user","目标用户","",FlowParamKind.UserPicker,required:false);
        public static List<FlowNodeDef> ByKind(FlowNodeKind kind)
        {
            var wanted = kind == FlowNodeKind.Trigger ? FlowNodeKind.Condition : kind;
            return Map.Where(kv => kv.Value.Kind == wanted).GroupBy(kv=>kv.Value).Select(g=>g.First().Value)
                .OrderBy(d => d.Kind == FlowNodeKind.Condition ? 0 : 1).ThenBy(d=>(int)d.Type).ToList();
        }
        public static List<FlowNodeDef> All() => Map.Select(kv => new FlowNodeDef{Type=kv.Key,Kind=kv.Value.Kind,Title=kv.Value.Title,Desc=kv.Value.Desc,Glyph=kv.Value.Glyph,Params=kv.Value.Params}).OrderBy(d=>(int)d.Type).ToList();
    }
}

namespace SoulLink.Services
{
    // Source distributions can omit private integrations. Missing policy hooks
    // must never turn a local command into a remotely editable action.
    internal static partial class DesktopCommandScope
    {
        internal static bool Ready
        {
            get
            {
                bool edit = false, delegation = false;
                CheckEditing(ref edit);
                CheckDelegation(ref delegation);
                return edit && delegation;
            }
        }

        static partial void CheckEditing(ref bool covered);
        static partial void CheckDelegation(ref bool covered);
    }
}
