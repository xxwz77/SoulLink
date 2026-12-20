using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace SoulLink.Services;

internal static partial class GameArchiveEngine
{
    // Map the optional game sections of a GOOD snapshot to the same progress entries as
    // manually maintained lists. Preserve unrelated entries when only one section was exported.
    private static int ReadExtensions(JsonObject obj, Archive data, JsonObject extras)
    {
        int count = 0;
        void Replace(string kind, string prefix, IEnumerable<Entry> incoming)
        {
            if (extras.ContainsKey(kind) || obj.ContainsKey(kind)) return;
            var rows = incoming.ToList();
            if (rows.Select(e => e.Key).Distinct().Count() != rows.Count)
                throw new InvalidDataException("游戏档案扩展数据中有重复标识。");
            if (!data.Extras.TryGetValue(kind, out var list)) data.Extras[kind] = list = [];
            list.RemoveAll(e => e.Key.StartsWith(prefix, StringComparison.Ordinal));
            list.AddRange(rows);
            count += rows.Count;
        }

        if (obj["gi_achievements"] is JsonArray achievements)
        {
            var finished = Ids(achievements).ToHashSet();
            var entries = finished.Order().Select(id => new Entry($"gi:achievement:{id}", $"成就 {id}", 1, 1, "已完成")).ToList();
            if (obj["gi_achievement_progress"] is JsonObject progress)
            {
                foreach (var (id, value) in progress)
                {
                    if (!int.TryParse(id, out int n) || n <= 0 || finished.Contains(n)) continue;
                    var row = Object(value, "gi_achievement_progress");
                    int total = Integer(row, "total", 0, int.MaxValue, 0);
                    if (total > 0) entries.Add(new Entry($"gi:achievement:{n}", $"成就 {n}",
                        Integer(row, "progress", 0, int.MaxValue, 0), total, "进度"));
                }
            }
            Replace("collections", "gi:achievement:", entries);
        }

        void Collect(JsonObject? source, string field, string label, string? nested = null)
        {
            var node = nested == null ? source?[field] : (source?[field] as JsonObject)?[nested];
            if (node is not JsonObject && node is not JsonArray) return;
            int size = node is JsonObject map ? map.Count : ((JsonArray)node).Count;
            string prefix = $"gi:collection:{field}:";
            Replace("collections", prefix, [new Entry(prefix + "count", label, size, Math.Max(size, 1), "已收集数量，档案未提供总数")]);
        }
        var collection = obj["gi_collections"] as JsonObject;
        Collect(collection, "blueprints", "摆设图纸");
        Collect(collection, "recipes", "食谱");
        Collect(collection, "spincrystals", "旋曜玉帛");
        Collect(collection, "furnishingSets", "摆设套装");
        Collect(collection, "crafting", "合成配方", "crafting");
        Collect(collection, "tcg", "七圣召唤卡牌", "cards");
        Collect(collection, "archive", "生物志", "livingBeings");
        Collect(obj["gi_wardrobe"] as JsonObject, "outfits", "装扮", "owned");
        Collect(obj["gi_wardrobe"] as JsonObject, "gliders", "风之翼", "owned");
        if (collection?["quests"] is JsonObject quests)
        {
            foreach (var state in new[] { "finished", "active" })
            {
                if (quests[state] is not JsonArray list) continue;
                string prefix = $"gi:quest:{state}:";
                bool done = state == "finished";
                Replace("quests", prefix, Ids(list).Distinct().Select(id =>
                    new Entry(prefix + id, $"任务 {id}", done ? 1 : 0, 1, done ? "已完成" : "进行中")));
            }
        }

        if (obj["gi_endgame"] is JsonObject endgame)
        {
            if (endgame["theater"] is JsonObject theater && theater.ContainsKey("season"))
            {
                var season = Integer(theater, "season", 0, int.MaxValue);
                var max = Integer(theater, "maxStars", 0, int.MaxValue, 0);
                if (max > 0) Replace("challenges", $"gi:theater:{season}:",
                    [new Entry($"gi:theater:{season}:stars", $"幻想真境剧诗 · 第 {season} 期",
                        Integer(theater, "stars", 0, max, 0), max, $"完成 {Integer(theater, "acts", 0, 100, 0)} 幕")]);
            }
            if ((endgame["abyss"] as JsonObject)?["periods"] is JsonArray periods)
            {
                foreach (var period in periods)
                {
                    var row = Object(period, "abyss.periods");
                    var season = Integer(row, "season", 0, int.MaxValue);
                    Replace("challenges", $"gi:abyss:{season}:", [new Entry($"gi:abyss:{season}:floor",
                        $"深境螺旋 · 第 {season} 期", Integer(row, "floor", 0, 12, 0), 12,
                        $"第 {Integer(row, "chamber", 0, 3, 0)} 间")]);
                }
            }
            if ((endgame["stygian"] as JsonObject)?["records"] is JsonArray records)
            {
                foreach (var record in records)
                {
                    var row = Object(record, "stygian.records");
                    if (row["fights"] is not JsonArray { Count: > 0 } fights) continue;
                    var season = Integer(row, "season", 0, int.MaxValue);
                    var difficulty = Integer(row, "difficulty", 0, int.MaxValue, 0);
                    var key = $"gi:stygian:{season}:{difficulty}:{Read(row, "at")}:";
                    Replace("challenges", key, [new Entry(key + "done", $"幽境危战 · 第 {season} 期",
                        fights.Count(f => Flag(Object(f, "fights"), "done")), fights.Count, $"难度 {difficulty}")]);
                }
            }
        }
        if (obj["gi_tasks"] is JsonObject tasks)
        {
            if (tasks["commissions"] is JsonObject commissions)
                Replace("todos", "gi:commission:", [new Entry("gi:commission:daily", "每日委托",
                    Integer(commissions, "finished", 0, int.MaxValue, 0), Integer(commissions, "total", 1, int.MaxValue, 4),
                    Flag(commissions, "claimed") ? "奖励已领取" : "奖励未领取")]);
            if (tasks["resin"] is JsonObject resin)
                Replace("todos", "gi:resin:", [new Entry("gi:resin:current", "原粹树脂",
                    Integer(resin, "value", 0, int.MaxValue, 0), 200, "导入时持有量")]);
            if (tasks["abyss"] is JsonObject abyss)
            {
                int max = Integer(abyss, "maxStars", 0, int.MaxValue, 0);
                if (max > 0) Replace("todos", "gi:abyss:", [new Entry("gi:abyss:stars", "深境螺旋",
                    Integer(abyss, "stars", 0, max, 0), max, "本期星数")]);
            }
        }
        return count;
    }

    private static IEnumerable<int> Ids(JsonArray rows)
    {
        foreach (var node in rows)
        {
            if (node is not JsonValue n || !n.TryGetValue<int>(out int id) || id <= 0)
                throw new InvalidDataException("任务和成就需要有效编号。");
            yield return id;
        }
    }
}
