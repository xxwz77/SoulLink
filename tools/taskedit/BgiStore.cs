using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SoulLink.TaskEdit
{
    /// <summary>
    /// 配置读取层（设计文档 §A）。只读/写 BGI 配置，绝不启停 BGI。
    ///
    /// ── 目录约定 ───────────────────────────────────────────────────
    ///   配置组  <bgiRoot>\User\ScriptGroup\*.json
    ///   一条龙  <bgiRoot>\User\OneDragon\*.json
    ///   JS 脚本 <bgiRoot>\User\JsScript\**（每目录含 manifest.json）
    ///   地图追踪 <bgiRoot>\User\AutoPathing\**（*.json 路线）
    ///   拾取名单 <bgiRoot>\User\pick_black_lists.txt / pick_fuzzy_black_lists.txt
    /// </summary>
    internal static class BgiStore
    {
        internal static string ScriptGroupDir(string root) => Path.Combine(root, "User", "ScriptGroup");
        internal static string OneDragonDir(string root) => Path.Combine(root, "User", "OneDragon");
        internal static string JsScriptDir(string root) => Path.Combine(root, "User", "JsScript");
        internal static string AutoPathingDir(string root) => Path.Combine(root, "User", "AutoPathing");
        private static string KeyMouseScriptDir(string root) => Path.Combine(root, "User", "KeyMouseScript");

        // ── 枚举 ──────────────────────────────────────────────────────

        internal static List<string> ListGroups(string root)
        {
            return ListJson(ScriptGroupDir(root));
        }

        internal static List<string> ListOneDragons(string root)
        {
            return ListJson(DragonFiles.CheckPath(OneDragonDir(root)));
        }

        private static List<string> ListJson(string dir)
        {
            var result = new List<string>();
            if (!Directory.Exists(dir)) return result;
            foreach (string f in Directory.GetFiles(dir, "*.json"))
            {
                string name = Path.GetFileNameWithoutExtension(f);
                if (name.StartsWith(".", StringComparison.Ordinal)) continue;   // 跳过隐藏/临时
                result.Add(name);
            }
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        // ── 读取单个 ──────────────────────────────────────────────────

        internal static JsonNode ReadGroup(string root, string name)
        {
            string file = DragonFiles.FilePath(ScriptGroupDir(root), name);
            if (!File.Exists(file)) throw new FileNotFoundException("配置组不存在：" + name);
            return BgiJson.Read(file);
        }

        internal static JsonNode ReadOneDragon(string root, string name)
        {
            string file = DragonFiles.FilePath(OneDragonDir(root), name);
            if (!File.Exists(file)) throw new FileNotFoundException("一条龙不存在：" + name);
            return BgiJson.Read(file);
        }

        // ── 可添加项 ──────────────────────────────────────────────────

        /// <summary>JS 脚本可添加列表：JsScript 下含 manifest.json 的子目录。</summary>
        internal static List<string> ListPickableJs(string root)
        {
            var result = new List<string>();
            string dir = JsScriptDir(root);
            if (!Directory.Exists(dir)) return result;
            foreach (string sub in Directory.GetDirectories(dir))
            {
                if (File.Exists(Path.Combine(sub, "manifest.json"))) result.Add(Path.GetFileName(sub));
            }
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        internal static object ListPickableJsDetails(string root) =>
            ListPickableJs(root).Select(folderName =>
            {
                string name = folderName;
                try
                {
                    string file = DragonFiles.CheckPath(Path.Combine(JsScriptDir(root), folderName, "manifest.json"));
                    var manifest = BgiJson.Read(file) as JsonObject;
                    var manifestName = (manifest?["name"] ?? manifest?["Name"]) as JsonValue;
                    if (manifestName != null && manifestName.TryGetValue<string>(out string value)
                        && !string.IsNullOrWhiteSpace(value))
                        name = value;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
                return new { name, folderName };
            }).ToArray();

        internal static string[] ListPickableKeyMouse(string root)
        {
            string dir = DragonFiles.CheckPath(KeyMouseScriptDir(root));
            if (!Directory.Exists(dir)) return [];
            return Directory.EnumerateFiles(dir, "*.*",
                new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Select(file => Path.GetRelativePath(dir, file))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        internal static string GetGroupDirectory(string root, string type, string folder)
        {
            string baseDir = Path.GetFullPath(type switch
            {
                "group" => ScriptGroupDir(root),
                "javascript" => JsScriptDir(root),
                "pathing" => AutoPathingDir(root),
                "keymouse" => KeyMouseScriptDir(root),
                _ => throw new ArgumentException("任务没有文件目录"),
            });
            if (type is "group" or "keymouse") folder = "";
            if (Path.IsPathRooted(folder) || folder.Split('/', '\\').Any(part => part is "." or ".."))
                throw new ArgumentException("任务目录无效");
            string full = DragonFiles.CheckPath(Path.Combine(baseDir, folder));
            if (!string.Equals(full, baseDir, StringComparison.OrdinalIgnoreCase)
                && !full.StartsWith(baseDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("任务目录无效");
            if (!Directory.Exists(full)) throw new FileNotFoundException("任务目录不存在");
            return full;
        }

        /// <summary>
        /// 地图追踪路线可添加列表。BGI 的「添加地图追踪任务」扫描
        /// User\AutoPathing 下的**顶层 *.json + 一层子目录内的 *.json**（相对路径），
        /// 不无限递归（更深层是「当前线路版本」等管理目录，不是可添加路线）。
        /// 实测 A1：顶层 11 个 json + 9 个分类子目录（CD采集路线/地方传奇/敌人与魔物…）。
        /// </summary>
        internal static List<string> ListPickablePathing(string root)
        {
            var result = new List<string>();
            string dir = AutoPathingDir(root);
            if (!Directory.Exists(dir)) return result;

            // 顶层 json
            foreach (string f in Directory.GetFiles(dir, "*.json"))
                result.Add(Path.GetFileName(f));

            // 一层子目录内的 json（相对路径）
            foreach (string sub in Directory.GetDirectories(dir))
            {
                string subName = Path.GetFileName(sub);
                if (subName.StartsWith(".", StringComparison.Ordinal)) continue;
                if (subName.Equals("current", StringComparison.OrdinalIgnoreCase)) continue;
                if (subName.Equals("installed", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (string f in Directory.GetFiles(sub, "*.json", SearchOption.TopDirectoryOnly))
                    result.Add(subName + "/" + Path.GetFileName(f));
            }
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        /// <summary>
        /// 独立任务列表由渠道内置项与已有配置中的任务名组成。
        /// </summary>
        internal static List<string> ListPickableSoloTasks(string root, bool teabag = false)
        {
            List<string> result = teabag
                ? ["锄地一条龙（联机）", "好感任务自动完成", "OCR切换武器", "配对界面切换角色",
                    "更新联机锄地线路", "联机锄地上线", "切换助手房间"]
                : ["AutoGeniusInvokation", "AutoWood", "AutoFight", "AutoDomain",
                    "AutoTrack", "AutoTrackPath", "AutoMusicGame", "AutoPathing"];
            foreach (string g in ListGroups(root))
            {
                try
                {
                    JsonNode node = ReadGroup(root, g);
                    if ((node["projects"] ?? node["Projects"]) is JsonArray arr)
                    {
                        foreach (var p in arr.OfType<JsonObject>())
                        {
                            string type = (p["type"] ?? p["Type"])?.GetValue<string>() ?? "";
                            if (type != "SoloTask") continue;
                            string soloName = (p["name"] ?? p["Name"])?.GetValue<string>() ?? "";
                            if (!string.IsNullOrWhiteSpace(soloName) && !result.Contains(soloName, StringComparer.OrdinalIgnoreCase))
                                result.Add(soloName);
                        }
                    }
                }
                catch { }
            }
            return result;
        }

        // ── 写入 ──────────────────────────────────────────────────────

        internal static string WriteGroup(string root, string name, JsonNode node, string backupDir)
        {
            string file = DragonFiles.FilePath(ScriptGroupDir(root), name);
            string json = BgiJson.Serialize(node);
            return BgiJson.WriteAtomic(file, json, backupDir);
        }

    }
}
