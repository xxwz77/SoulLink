using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SoulLink.Services;

internal static partial class GameArchiveEngine
{
    private static readonly string[] Inventory = ["characters", "weapons", "artifacts", "materials"];

    private static ImportResult ImportGood(JsonObject obj, Archive data)
    {
        int count = 0;
        bool found = false;
        foreach (var section in Inventory)
        {
            if (!obj.ContainsKey(section)) continue;
            found = true;
            if (section == "materials")
            {
                var materials = Object(obj[section], section);
                foreach (var (key, value) in materials)
                {
                    if (string.IsNullOrWhiteSpace(key) || key.Length > 128 || key.Any(char.IsControl)
                        || value?.GetValueKind() != JsonValueKind.Number)
                        throw new InvalidDataException("材料名称或数量格式错误。");
                    Integer(materials, key, 0, int.MaxValue);
                }
                count += materials.Count;
            }
            else
            {
                var identities = new HashSet<string>(StringComparer.Ordinal);
                foreach (var node in ArrayOf(obj, section))
                {
                    var item = Object(node, section);
                    CheckUid(item, data.Uid);
                    var id = Read(item, section == "characters" ? "key" : "gi_guid");
                    if (id != "" && !identities.Add(id)) throw new InvalidDataException("角色或装备标识重复。");
                    Describe(item, section);
                    count++;
                }
            }
            data.Good[section] = obj[section]!.DeepClone();
        }
        var extras = obj.ContainsKey("extras") ? Object(obj["extras"], "extras") : new JsonObject();
        foreach (var kind in ExtraKeys)
        {
            if (!extras.ContainsKey(kind) && !obj.ContainsKey(kind)) continue;
            if (extras.ContainsKey(kind) && obj.ContainsKey(kind)) throw new InvalidDataException("扩展栏目重复。");
            found = true;
            var entries = new List<Entry>();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var value in ArrayOf(extras.ContainsKey(kind) ? extras : obj, kind))
            {
                var row = Object(value, kind);
                CheckUid(row, data.Uid);
                var key = Read(row, "key", true);
                if (!keys.Add(key)) throw new InvalidDataException("扩展记录标识重复。");
                entries.Add(new Entry(key, Read(row, "name", true), Integer(row, "current", 0, int.MaxValue, 0),
                    Integer(row, "target", 1, int.MaxValue, 1), Read(row, "note", max: 1024)));
            }
            data.Extras[kind] = entries;
            count += entries.Count;
        }
        int imported = ReadExtensions(obj, data, extras);
        count += imported;
        if (!found && imported == 0) throw new InvalidDataException("GOOD 未包含可导入的栏目。");
        foreach (var field in new[] { "gi_player", "gi_characters", "timestamp", "source" })
            if (obj.ContainsKey(field)) data.Good[field] = obj[field]?.DeepClone();
        data.Good["format"] = "GOOD";
        data.Good["version"] = 3;
        return new ImportResult(data, "GOOD", count, 0);
    }

    private static bool Flag(JsonObject row, string key) =>
        !row.ContainsKey(key) ? false : row[key]?.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidDataException($"字段 {key} 必须为布尔值。")
        };

    private static Row Describe(JsonObject row, string section)
    {
        bool artifact = section == "artifacts";
        var key = Read(row, artifact ? "setKey" : "key", true);
        int level = Integer(row, "level", artifact ? 0 : 1, artifact ? 20 : section == "weapons" ? 90 : 100, artifact ? 0 : null);
        int ascension = artifact ? 0 : Integer(row, "ascension", 0, 6, 0);
        if (section == "characters")
        {
            var talent = Object(row["talent"], "talent");
            var talents = new[] { "auto", "skill", "burst" }.Select(k => Integer(talent, k, 0, 15));
            var constellation = Integer(row, "constellation", 0, 6, 0);
            return new Row(key, Name(key), $"等级 {level} · 突破 {ascension} · {constellation} 命 · 天赋 {string.Join("/", talents)}", 1);
        }
        string owner = Read(row, "location");
        string detail = (owner == "" ? "未装备" : Name(owner)) + (Flag(row, "lock") ? " · 已锁定" : "");
        if (!artifact)
        {
            int refinement = Integer(row, "refinement", 1, 5);
            return new Row(key, Name(key), $"等级 {level} · 突破 {ascension} · 精炼 {refinement} · {detail}", 1);
        }
        var slot = Read(row, "slotKey", true);
        if (slot is not ("flower" or "plume" or "sands" or "goblet" or "circlet"))
            throw new InvalidDataException("圣遗物部位无效。");
        var rarity = Integer(row, "rarity", 1, 5);
        var main = Read(row, "mainStatKey", true);
        var parts = new List<string> { $"{rarity}星 +{level}", Name(slot), Name(main), detail };
        foreach (var field in new[] { "substats", "unactivatedSubstats" })
        {
            if (!row.ContainsKey(field)) continue;
            var stats = ArrayOf(row, field);
            if (stats.Count > 4) throw new InvalidDataException("圣遗物副词条超过 4 个。");
            foreach (var stat in stats)
            {
                var sub = Object(stat, field);
                var subKey = Read(sub, "key");
                if (subKey == "") continue;
                if (sub["value"] is not JsonValue value || !value.TryGetValue<double>(out var n)
                    || !double.IsFinite(n) || n < 0) throw new InvalidDataException("副词条数值无效。");
                parts.Add((field == "substats" ? "" : "未激活 ") + Name(subKey) + $" +{n:0.##}" + (subKey.EndsWith('_') ? "%" : ""));
            }
        }
        if (row.ContainsKey("totalRolls")) parts.Add($"总词条 {Integer(row, "totalRolls", 0, 9)}");
        if (Flag(row, "astralMark")) parts.Add("星标");
        if (Flag(row, "elixirCrafted") || Flag(row, "elixerCrafted")) parts.Add("定向制作");
        return new Row(key, Name(key), string.Join(" · ", parts), 1);
    }

    public static Row[] Rows(Archive data, string section)
    {
        if (section == "ugc")
            return data.Ugc.Select(node =>
            {
                var item = Object(node, section);
                return new Row(Read(item, "item_id"), Read(item, "item_name"),
                    $"{Read(item, "time")} · {Read(item, "item_type")} · {Read(item, "rank_type")}星 · 期数 {Read(item, "schedule_id")}", 1);
            }).ToArray();
        if (data.Extras.TryGetValue(section, out var extras))
            return extras.Select(e => new Row(e.Key, e.Name, $"{e.Current}/{e.Target} {e.Note}".Trim(), e.Current)).ToArray();
        if (!Inventory.Contains(section) || data.Good[section] == null) return [];
        if (section == "materials")
        {
            var materials = Object(data.Good[section], section);
            return materials.Select(kv => new Row(kv.Key, Name(kv.Key), kv.Key, Integer(materials, kv.Key, 0, int.MaxValue))).ToArray();
        }
        return ArrayOf(data.Good, section).Select(item => Describe(Object(item, section), section)).ToArray();
    }

    public static string ExportGood(Archive data)
    {
        if (!IsUid(data.Uid) || (!Inventory.Any(data.Good.ContainsKey) && !ExtraKeys.Any(data.Extras.ContainsKey)))
            throw new InvalidDataException("当前档案没有 GOOD 数据。");
        var obj = new JsonObject
        {
            ["format"] = "GOOD", ["version"] = 3, ["source"] = "SoulLink",
            ["gi_player"] = new JsonObject { ["uid"] = data.Uid[0] == '0' ? JsonValue.Create(data.Uid) : JsonValue.Create(long.Parse(data.Uid, Invariant)) }
        };
        foreach (var key in Inventory)
            if (data.Good.ContainsKey(key)) obj[key] = data.Good[key]?.DeepClone();
        var extras = new JsonObject();
        foreach (var kind in ExtraKeys)
            if (data.Extras.TryGetValue(kind, out var list))
                extras[kind] = JsonSerializer.SerializeToNode(list, JsonSerializerOptions.Web);
        if (extras.Count > 0) obj["extras"] = extras;
        return obj.ToJsonString();
    }
}
