using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SoulLink.Models;
using System.Text.RegularExpressions;

namespace SoulLink.Services
{
    /// <summary>狗粮当天的收尾路线结论。</summary>
    public enum DogfoodEndingRoute
    {
        /// <summary>无法判断（无记录 / 非当日 / 文件缺失）。</summary>
        Unknown = 0,
        /// <summary>收尾额外A —— 走联机，自己不拾取。</summary>
        EndingA = 1,
        /// <summary>收尾额外B —— 自己跑完，需要跳转别的一条龙。</summary>
        EndingB = 2
    }

    /// <summary>一次狗粮记录的读取结果。</summary>
    public sealed class DogfoodRecord
    {
        /// <summary>结论。</summary>
        public DogfoodEndingRoute Route = DogfoodEndingRoute.Unknown;
        /// <summary>记录日期（yyyy/MM/dd）。</summary>
        public string Date = "";
        /// <summary>当日经验。</summary>
        public long Exp;
        /// <summary>当日摩拉（仅展示，不参与判断）。</summary>
        public long Mora;
        /// <summary>记录所属的"业务日"（04:00 分界后的日期）。</summary>
        public DateTime BusinessDay = DateTime.MinValue;
        /// <summary>结论是否有效（读到、且是当个业务日）。</summary>
        public bool IsValid;
        /// <summary>无效时的原因，便于日志/界面说明。</summary>
        public string Reason = "";

        /// <summary>经验是否已达到该路线的参考上限（达到后不必再解析日志）。</summary>
        public bool ExpReachedLimit => IsValid && Exp >= LimitFor(Route);

        /// <summary>按路线返回经验参考上限。</summary>
        public static long LimitFor(DogfoodEndingRoute route)
            => route == DogfoodEndingRoute.EndingA ? 130000L : 50000L;
    }

    /// <summary>
    /// 读取 AAA-Artifacts-Bulk-Supply 的 records 文件，判断**当天**的收尾路线。
    ///
    /// ★ 数据来源（实测确认）：
    ///   &lt;BGI&gt;/User/JsScript/AAA-Artifacts-Bulk-Supply/records/&lt;accountName&gt;.txt
    ///   内容形如：
    ///     日期:2026/11/17，运行收尾路线收尾额外A，狗粮经验142480，摩拉38957
    ///
    /// ★ 为什么用它：
    ///   这行由狗粮脚本在整轮跑完时写入（main.js 第 190 行 writeRecord），
    ///   是脚本自己算出的最终结论，不需要复现算法，也不受日志滚动影响。
    ///   A = 走联机（自己不拾取）；B = 自己跑（应跳转别的一条龙）。
    ///
    /// ★ 当日判定（严格）：
    ///   BGI 以北京时间 04:00 作为一天的分界（凌晨 1 点仍算前一天）。
    ///   这里用同样的分界计算"业务日"，只有记录日期 == 当前业务日才算有效，
    ///   绝不接受昨天的数据 —— 否则会出现"昨天B线，今天误触发跳转"。
    /// </summary>
    public static partial class DogfoodRecordReader
    {
        /// <summary>只解析 日期 + 收尾路线；经验/摩拉是可选的附加信息。</summary>
        [GeneratedRegex(@"日期\s*[:：]\s*(?<date>\d{4}/\d{2}/\d{2})\s*[，,]\s*运行收尾路线\s*(?<route>收尾额外[AB])", RegexOptions.Compiled)]
        private static partial Regex RxDaily();

        /// <summary>经验（可选，用于显示与上限判断）。</summary>
        [GeneratedRegex(@"狗粮经验\s*(?<exp>-?\d+)", RegexOptions.Compiled)]
        private static partial Regex RxExp();
        [GeneratedRegex(@"摩拉\s*(?<mora>-?\d+)", RegexOptions.Compiled)]
        private static partial Regex RxMora();

        /// <summary>狗粮脚本目录名（固定）。</summary>
        public const string ScriptFolder = "AAA-Artifacts-Bulk-Supply";

        /// <summary>
        /// 产出 records/*.txt 的那个配置组名（默认「狗粮批发」）。
        /// ★ 2026-11-26：主界面汇总时要**排除**这一组，因为它已由 records 文件单独给出
        ///   （否则同一份收益被算两次，界面出现「经验 +61,740 · 其他组 +148,680」这种自相矛盾）。
        ///   ★ 仅在「汇总去重」这一处使用；采集层解析锚点**绝不**依赖组名
        ///     （用户要求：别人配置组名字可能不一样，按日志格式来）。
        /// </summary>
        public const string RecordsSourceGroup = "狗粮批发";

        /// <summary>BGI 默认日界；流程可显式选 00:00。</summary>
        public const int DayBoundaryHour = 4;

        /// <summary>
        /// 计算当前"业务日"：04:00 之前算前一天。
        /// </summary>
        public static DateTime CurrentBusinessDay(DateTime? now = null, int boundaryHour = DayBoundaryHour)
            => PlcLogic.BusinessDay(now ?? DateTime.Now, boundaryHour);

        /// <summary>从 BetterGI.exe 目录推导 records 文件路径。</summary>
        public static string ResolveRecordPath(string? bgiExePath, string? accountName)
        {
            string dir = InstallDirectory(bgiExePath);
            return dir.Length == 0 ? "" : RecordPath(dir, ScriptAccountName(accountName));
        }

        internal static string InstallDirectory(string? exePath)
        {
            string directory;
            try
            {
                if (string.IsNullOrWhiteSpace(exePath) || string.IsNullOrWhiteSpace(Path.GetDirectoryName(exePath))) return "";
                directory = Path.GetDirectoryName(Path.GetFullPath(exePath))!;
            }
            catch (ArgumentException) { return ""; }
            catch (IOException) { return ""; }
            try { return new DirectoryInfo(directory).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? directory; }
            catch (IOException) { return directory; }
            catch (UnauthorizedAccessException) { return directory; }
        }

        private static string RecordsDirectory(string directory)
            => Path.Combine(directory, "User", "JsScript", ScriptFolder, "records");

        private static string RecordPath(string directory, string name)
            => Path.Combine(RecordsDirectory(directory), name + ".txt");

        private static string ScriptAccountName(string? name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 255
                || name[0] == ' ' || name[^1] == ' ' || name.EndsWith('.')
                || name.Any(ch => char.IsControl(ch) || "\\/:*?\"<>|".Contains(ch))) return "默认账户";
            string device = name.Split('.')[0];
            if (Regex.IsMatch(device, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return "默认账户";
            return name;
        }

        /// <summary>从指定配置组中读取该狗粮脚本自己的 accountName。</summary>
        public static string ResolveAccountName(string? bgiExePath, string? scriptGroupName = "狗粮批发")
        {
            string directory = InstallDirectory(bgiExePath);
            string group = string.IsNullOrWhiteSpace(scriptGroupName) ? RecordsSourceGroup : scriptGroupName;
            if (directory.Length == 0 || group != Path.GetFileName(group)) return "";
            var names = ReadProjectAccounts(Path.Combine(directory, "User", "ScriptGroup", group + ".json"));
            return names.Count == 1 ? names.First() : "";
        }

        private static HashSet<string> ReadProjectAccounts(string path)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(path)) return names;
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var config = JsonDocument.Parse(file, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                var projects = Property(config.RootElement, "projects");
                if (projects.ValueKind != JsonValueKind.Array) return names;
                foreach (var project in projects.EnumerateArray())
                {
                    string? folder = TextProperty(project, "folderName");
                    string? type = TextProperty(project, "type");
                    if (!string.IsNullOrEmpty(type) && !string.Equals(type, "Javascript", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.Equals(string.IsNullOrEmpty(folder) ? TextProperty(project, "name") : folder,
                        ScriptFolder, StringComparison.OrdinalIgnoreCase)) continue;
                    var settings = Property(project, "jsScriptSettingsObject");
                    var name = Property(settings, "accountName");
                    if (name.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String)
                        names.Add(ScriptAccountName(name.ValueKind == JsonValueKind.String ? name.GetString() : null));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (JsonException) { }
            return names;
        }

        private static JsonElement Property(JsonElement element, string key)
        {
            if (element.ValueKind == JsonValueKind.Object)
                foreach (var property in element.EnumerateObject())
                    if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                        return property.Value;
            return default;
        }

        private static string? TextProperty(JsonElement element, string key)
            => Property(element, key) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;

        internal static bool IsUid(string? value)
            => !string.IsNullOrEmpty(value) && value.All(char.IsAsciiDigit);

        internal sealed record Source(string Path = "", string Reason = "");

        internal static Source ResolveSource(string directory, bool shared, string? role, bool duplicateRole,
            Func<string, bool>? hasRecord = null)
        {
            if (directory.Length == 0) return new(Reason: "未配置 BGI 路径");
            try
            {
                if (IsUid(role) && !duplicateRole)
                {
                    string selected = RecordPath(directory, role!);
                    if (File.Exists(selected)) return new(selected);
                }
                if (shared) return new(Reason: "多个账号共用 BGI 目录，无法确认本账号的狗粮记录");

                string recordsDirectory = RecordsDirectory(directory);
                if (!Directory.Exists(recordsDirectory)) return new(Reason: "未找到狗粮脚本的记录目录");
                var files = Directory.EnumerateFiles(recordsDirectory, "*.txt").ToArray();
                if (files.Length == 0) return new(Reason: "未找到本账号的狗粮记录文件");
                if (files.Length == 1) return new(files[0]);
                hasRecord ??= file => Parse(file).Any(row => row.BusinessDay != DateTime.MinValue);

                string groups = Path.Combine(directory, "User", "ScriptGroup");
                if (Directory.Exists(groups))
                {
                    var names = Directory.EnumerateFiles(groups, "*.json")
                        .SelectMany(ReadProjectAccounts).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var configured = files.Where(file => names.Contains(Path.GetFileNameWithoutExtension(file))).ToArray();
                    if (configured.Length == 1 && hasRecord(configured[0])) return new(configured[0]);
                }
                var valid = files.Where(hasRecord).Take(2).ToArray();
                if (valid.Length == 1) return new(valid[0]);
                return new(Reason: valid.Length == 0 ? "没有可识别的狗粮记录" : "找到多份候选记录，无法确认本账号的狗粮记录");
            }
            catch (IOException) { return new(Reason: "暂时无法读取狗粮记录"); }
            catch (UnauthorizedAccessException) { return new(Reason: "当前权限无法读取狗粮记录"); }
        }

        /// <summary>解析全部原始记录；是否属于“今日”由调用方的日界决定。</summary>
        public static List<DogfoodRecord> Parse(string recordFile)
        {
            FileReadCount++;
            var records = new List<DogfoodRecord>();
            try
            {
                if (string.IsNullOrWhiteSpace(recordFile) || !File.Exists(recordFile)) return records;

                // 最新记录在文件最前面，只读前 64KB 即可
                string head;
                using (var fs = new FileStream(recordFile, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    int take = (int)Math.Min(fs.Length, 64 * 1024);
                    var buf = new byte[take];
                    int got = fs.Read(buf, 0, take);
                    head = System.Text.Encoding.UTF8.GetString(buf, 0, got);
                }

                var all = RxDaily().Matches(head);
                foreach (Match m0 in all)
                {
                var record = new DogfoodRecord
                {
                    Date = m0.Groups["date"].Value,
                    Route = m0.Groups["route"].Value == "收尾额外A" ? DogfoodEndingRoute.EndingA : DogfoodEndingRoute.EndingB
                };

                // 经验/摩拉：从该条记录所在行取（仅在原文里找，避免跨行串值）
                try
                {
                    int pos = m0.Index;
                    int nl = head.IndexOf('\n', pos);
                    string line = nl > pos ? head.Substring(pos, nl - pos) : head.Substring(pos);
                    var me = RxExp().Match(line);
                    if (me.Success) long.TryParse(me.Groups["exp"].Value, out record.Exp);
                    var mm = RxMora().Match(line);
                    if (mm.Success) long.TryParse(mm.Groups["mora"].Value, out record.Mora);
                }
                catch { }

                if (DateTime.TryParseExact(record.Date, "yyyy/MM/dd",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var day)) record.BusinessDay = day;
                records.Add(record);
                }
                return records;
            }
            catch { return records; }
        }
        /// <summary>把原始记录投影到指定业务日，不改变原记录。</summary>
        public static DogfoodRecord ForDay(DogfoodRecord source, DateTime now, int boundaryHour)
        {
            var cur = PlcLogic.BusinessDay(now, boundaryHour);
            var r = new DogfoodRecord { Date=source.Date, Route=source.Route, Exp=source.Exp, Mora=source.Mora, BusinessDay=source.BusinessDay };
            if (r.BusinessDay != cur)
            {
                r.Reason = r.BusinessDay == DateTime.MinValue ? "没有可识别的记录" : "最近记录是 " + r.Date + "，不是当前业务日 " + cur.ToString("yyyy/MM/dd");
                r.Route = DogfoodEndingRoute.Unknown;
            }
            else r.IsValid = true;
            return r;
        }
        public static DogfoodRecord Read(string recordFile, DateTime? now = null, int boundaryHour = DayBoundaryHour)
        {
            var time = now ?? DateTime.Now;
            var records = Parse(recordFile);
            var result = records.Select(r => ForDay(r, time, boundaryHour)).FirstOrDefault(r => r.IsValid)
                ?? ForDay(records.FirstOrDefault() ?? new DogfoodRecord(), time, boundaryHour);
            if (records.Count == 0) result.Reason = "找不到记录文件或没有可识别的条目";
            return result;
        }
        public static List<DogfoodRecord> ReadAllForBgi(string? bgiExePath, out string recordFile, string? scriptGroupName = "狗粮批发")
        {
            string account = ResolveAccountName(bgiExePath, scriptGroupName);
            recordFile = account.Length > 0 ? ResolveRecordPath(bgiExePath, account) : "";
            if (!File.Exists(recordFile)) recordFile = ResolveSource(InstallDirectory(bgiExePath), false, null, false).Path;
            return Parse(recordFile);
        }
        internal static long FileReadCount;
        public static DogfoodRecord ReadForBgi(string? bgiExePath, string? scriptGroupName = "狗粮批发", DateTime? now = null, int boundaryHour = DayBoundaryHour)
        {
            var records = ReadAllForBgi(bgiExePath, out _, scriptGroupName);
            var time = now ?? DateTime.Now;
            return records.Select(r => ForDay(r, time, boundaryHour)).FirstOrDefault(r => r.IsValid)
                ?? ForDay(records.FirstOrDefault() ?? new DogfoodRecord(), time, boundaryHour);
        }
    }
}
