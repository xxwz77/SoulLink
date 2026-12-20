using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace SoulLink.Services;

internal static partial class GameArchiveEngine
{
    private static IEnumerable<Wish> Ordered(IEnumerable<Wish> source) => source.OrderBy(w => w.Time, StringComparer.Ordinal)
        .ThenBy(w => w.Id.Length).ThenBy(w => w.Id, StringComparer.Ordinal);

    private static string Digits(JsonObject row, string key, bool optional = false)
    {
        var text = Read(row, key, !optional, 19);
        if (!text.All(char.IsAsciiDigit)) throw new InvalidDataException($"字段 {key} 需要数字。");
        return text;
    }

    private static string WishTime(JsonObject row)
    {
        var time = Read(row, "time", true);
        if (!DateTime.TryParseExact(time, "yyyy-MM-dd HH:mm:ss", Invariant, DateTimeStyles.None, out _))
            throw new InvalidDataException("祈愿时间格式应为 yyyy-MM-dd HH:mm:ss。");
        return time;
    }

    private static ImportResult ImportWishes(JsonObject obj, Archive data)
    {
        var info = Object(obj["info"], "info");
        CheckUid(info, data.Uid);
        var wishes = data.Wishes.ToDictionary(w => w.Id, StringComparer.Ordinal);
        var ugc = data.Ugc.Select(v => Object(v, "hk4e_ugc")).ToDictionary(v => Digits(v, "id"), StringComparer.Ordinal);
        int added = 0, duplicates = 0;
        bool legacy = obj.ContainsKey("list") && !obj.ContainsKey("hk4e") && !obj.ContainsKey("hk4e_ugc");
        string version = Read(info, "uigf_version");
        if (version == "") version = Read(info, "version");
        bool old = legacy && version.TrimStart('v', 'V') is "2.2" or "2.3";
        int defaultZone = data.Uid[..^8] switch { "6" or "16" => -5, "7" or "17" => 1, _ => 8 };
        foreach (var section in new[] { "hk4e", "hk4e_ugc" })
        {
            JsonObject? account = legacy && section == "hk4e" ? info :
                (obj[section] as JsonArray)?.OfType<JsonObject>().SingleOrDefault(a => UidOf(a) == data.Uid);
            if (account == null) continue;
            var zone = legacy ? Integer(info, "region_time_zone", -12, 14, defaultZone) :
                Integer(account, "timezone", -12, 14, defaultZone);
            if ((wishes.Count != 0 || ugc.Count != 0) && zone != data.Timezone)
                throw new InvalidDataException("导入时区与已有记录不符，无法安全合并。");
            data.Timezone = zone;
            string lang = Read(account, "lang").ToLowerInvariant();
            if (lang != "" && wishes.Count == 0) data.Lang = lang;
            var rows = ArrayOf(legacy ? obj : account, "list");
            var legacySequence = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var value in rows)
            {
                var row = Object(value, "list");
                CheckUid(row, data.Uid);
                if (section == "hk4e_ugc")
                {
                    var entry = ReadUgc(row);
                    var id = Digits(entry, "id");
                    if (ugc.TryAdd(id, entry)) added++;
                    else
                    {
                        if (new[] { "time", "item_id", "schedule_id", "op_gacha_type" }.Any(k => Read(ugc[id], k) != Read(entry, k)))
                            throw new InvalidDataException("千星奇域记录 ID 冲突。");
                        duplicates++;
                    }
                    continue;
                }
                var w = ReadWish(row, old, legacySequence);
                if (wishes.TryAdd(w.Id, w)) added++;
                else
                {
                    var prev = wishes[w.Id];
                    if (prev.Time != w.Time || prev.Pool != w.Pool ||
                        (prev.Rank != 0 && w.Rank != 0 && prev.Rank != w.Rank) ||
                        (prev.ItemId != "" && w.ItemId != "" ? prev.ItemId != w.ItemId :
                            w.Name != "" && prev.Name != "" && prev.Name != w.Name))
                        throw new InvalidDataException("祈愿记录 ID 冲突，请核对账号和导出文件。");
                    wishes[w.Id] = prev with
                    {
                        Rank = prev.Rank == 0 ? w.Rank : prev.Rank,
                        Name = prev.Name == "" ? w.Name : prev.Name,
                        ItemType = prev.ItemType == "" ? w.ItemType : prev.ItemType,
                        ItemId = prev.ItemId == "" ? w.ItemId : prev.ItemId
                    };
                    duplicates++;
                }
            }
        }
        if (added + duplicates == 0) throw new InvalidDataException("所选 UID 没有可导入的祈愿记录。");
        data.Wishes = Ordered(wishes.Values).ToList();
        data.Ugc = new JsonArray(ugc.Values.OrderBy(n => Read(n, "time"), StringComparer.Ordinal)
            .ThenBy(n => Read(n, "id").Length).ThenBy(n => Read(n, "id"), StringComparer.Ordinal).Select(x => x.DeepClone()).ToArray());
        return new ImportResult(data, "UIGF", added, duplicates);
    }

    private static JsonObject ReadUgc(JsonObject row)
    {
        var type = Read(row, "op_gacha_type", true);
        if (type is not ("1000" or "2000" or "20011" or "20012" or "20021" or "20022"))
            throw new InvalidDataException("不支持的千星奇域类型。");
        return new JsonObject
        {
            ["id"] = Digits(row, "id"), ["time"] = WishTime(row), ["item_id"] = Digits(row, "item_id"),
            ["schedule_id"] = Digits(row, "schedule_id"), ["rank_type"] = Digits(row, "rank_type"),
            ["op_gacha_type"] = type, ["item_name"] = Read(row, "item_name", true), ["item_type"] = Read(row, "item_type", true)
        };
    }

    private static Wish ReadWish(JsonObject row, bool old, Dictionary<string, int> legacySequence)
    {
        string time = WishTime(row), pool = Read(row, "gacha_type", true);
        if (pool is not ("100" or "200" or "301" or "400" or "302" or "500"))
            throw new InvalidDataException("不支持的祈愿卡池。");
        string shared = Read(row, "uigf_gacha_type");
        if (shared != "" && shared != SharedPool(pool)) throw new InvalidDataException("卡池与保底分组不一致。");
        Integer(row, "count", 1, 1, 1);
        string id = Digits(row, "id", old);
        if (id == "")
        {
            // Pre-1.3 wishes have no ID. Allocate stable slots within each second, preserving ten-pulls.
            int n = legacySequence.GetValueOrDefault(time);
            if (n >= 1000) throw new InvalidDataException("旧版祈愿同一秒的记录过多。");
            legacySequence[time] = n + 1;
            id = string.Concat(time.Where(char.IsAsciiDigit)) + n.ToString("D3", Invariant);
        }
        string item = Digits(row, "item_id", true), name = Read(row, "name"), kind = Read(row, "item_type");
        if (item == "0") item = "";
        if (item == "" && name == "") throw new InvalidDataException("祈愿记录缺少物品编号和名称。");
        int rank = Read(row, "rank_type") == "" ? 0 : Integer(row, "rank_type", 3, 5);
        if (Tables.Value.Items.TryGetValue(item, out var key))
        {
            if (name == "") name = Name(key);
            if (kind == "") kind = item.Length == 8 ? "角色" : "武器";
            if (rank == 0) rank = Tables.Value.Ranks.GetValueOrDefault(item);
        }
        return new Wish(id, pool, item, name, kind, rank, time);
    }

    public static string ExportUigf(Archive data)
    {
        if (!IsUid(data.Uid) || (data.Wishes.Count == 0 && data.Ugc.Count == 0))
            throw new InvalidDataException("当前档案没有祈愿记录。");
        var list = new JsonArray();
        foreach (var w in Ordered(data.Wishes))
        {
            var record = new JsonObject
            {
                ["id"] = w.Id, ["time"] = w.Time, ["gacha_type"] = w.Pool,
                ["uigf_gacha_type"] = SharedPool(w.Pool), ["item_id"] = w.ItemId, ["count"] = "1"
            };
            if (w.Rank > 0) record["rank_type"] = w.Rank.ToString(Invariant);
            if (w.Name.Length > 0) record["name"] = w.Name;
            if (w.ItemType.Length > 0) record["item_type"] = w.ItemType;
            list.Add(record);
        }
        var file = new JsonObject
        {
            ["info"] = new JsonObject
            {
                ["export_timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ["export_app"] = "SoulLink", ["version"] = "v4.2",
                ["export_app_version"] = typeof(GameArchiveEngine).Assembly.GetName().Version?.ToString() ?? "1.0"
            }
        };
        JsonArray Accounts(JsonNode records)
        {
            var account = new JsonObject { ["uid"] = data.Uid, ["timezone"] = data.Timezone, ["list"] = records };
            if (data.Lang is "de-de" or "en-us" or "es-es" or "fr-fr" or "id-id" or "it-it" or "ja-jp"
                or "ko-kr" or "pt-pt" or "ru-ru" or "th-th" or "tr-tr" or "vi-vn" or "zh-cn" or "zh-tw")
                account["lang"] = data.Lang;
            return new JsonArray(account);
        }
        if (list.Count > 0) file["hk4e"] = Accounts(list);
        if (data.Ugc.Count > 0) file["hk4e_ugc"] = Accounts(data.Ugc.DeepClone());
        return file.ToJsonString();
    }
}
