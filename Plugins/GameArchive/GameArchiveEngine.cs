using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SoulLink.Services;

internal static partial class GameArchiveEngine
{
    public sealed class Archive
    {
        public string Uid { get; set; } = "";
        public int Timezone { get; set; } = 8;
        public string Lang { get; set; } = "zh-cn";
        public JsonObject Good { get; set; } = new();
        public JsonArray Ugc { get; set; } = [];
        public List<Wish> Wishes { get; set; } = [];
        public Dictionary<string, List<Entry>> Extras { get; set; } = new(StringComparer.Ordinal);
    }

    public sealed record Wish(string Id, string Pool, string ItemId, string Name, string ItemType, int Rank, string Time);
    public sealed record Entry(string Key, string Name, int Current, int Target, string Note);
    public sealed record ImportResult(Archive Data, string Format, int Added, int Duplicates);
    public sealed record Row(string Key, string Name, string Detail, int Count);
    public sealed record Goal(string Key, int Target, int ResinPerRun = 0, double YieldPerRun = 0);
    public sealed record Gap(string Key, string Name, int? Have, int Target, int Craft, int? Missing, int? Resin);
    public sealed record PoolStats(string Pool, string Name, int Total, int Five, int Four,
        int Pity, int Limit, double Average, string LastFive, int Unknown = 0);
    public sealed record Prediction(int Target, double Probability, int GuaranteedAt);

    private static readonly string[] ExtraKeys = ["collections", "quests", "challenges", "todos"];
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static bool IsUid(string uid) => uid is { Length: 9 or 10 } && uid.All(char.IsAsciiDigit);

    private static string Read(JsonObject obj, string field, bool required = false, int max = 128)
    {
        var v = obj[field];
        string value = v?.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.Number => v.ToJsonString(),
            null => "",
            _ => throw new InvalidDataException($"字段 {field} 类型错误。")
        };
        if (value.Length > max || (required && string.IsNullOrWhiteSpace(value)) || value.Any(char.IsControl))
            throw new InvalidDataException($"字段 {field} 为空、过长或含控制字符。");
        return value;
    }

    private static int Integer(JsonObject obj, string field, int min, int max, int? fallback = null)
    {
        if (!obj.ContainsKey(field) && fallback.HasValue) return fallback.Value;
        if (int.TryParse(Read(obj, field), NumberStyles.AllowLeadingSign, Invariant, out int n) && n >= min && n <= max)
            return n;
        throw new InvalidDataException($"字段 {field} 需要 {min} 至 {max} 之间的整数。");
    }

    private static JsonObject Object(JsonNode? node, string field) => node as JsonObject
        ?? throw new InvalidDataException($"字段 {field} 必须为对象。");

    private static JsonArray ArrayOf(JsonObject obj, string field) => obj[field] as JsonArray
        ?? throw new InvalidDataException($"字段 {field} 必须为数组。");

    private static JsonObject Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 32 * 1024 * 1024)
            throw new InvalidDataException("档案为空或超过 32 MiB。");
        try
        {
            return Object(JsonNode.Parse(json.TrimStart('\uFEFF'), documentOptions: new JsonDocumentOptions
                { AllowDuplicateProperties = false, MaxDepth = 24 }), "JSON");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"档案第 {ex.LineNumber + 1} 行 JSON 无效、字段重复或嵌套过深。", ex);
        }
    }

    private static string UidOf(JsonObject obj)
    {
        string uid = Read(obj, "uid");
        if (obj.ContainsKey("uid") && !IsUid(uid)) throw new InvalidDataException("UID 必须是 9 至 10 位数字。");
        return uid;
    }

    private static void CheckUid(JsonObject obj, string uid)
    {
        if (UidOf(obj) is { Length: > 0 } id && id != uid)
            throw new InvalidDataException("档案包含与所选 UID 不符的数据。");
    }

    public static string[] ListUids(string json) => Inspect(Parse(json)).Uids;

    private static (string Format, string[] Uids) Inspect(JsonObject obj)
    {
        if (Read(obj, "format") == "GOOD")
        {
            Integer(obj, "version", 3, 3);
            if (obj.ContainsKey("hk4e") || obj.ContainsKey("list"))
                throw new InvalidDataException("需要单独的 GOOD v3 文件。");
            string id = UidOf(obj);
            foreach (var field in new[] { "info", "gi_player" })
            {
                if (!obj.ContainsKey(field)) continue;
                var meta = Object(obj[field], field);
                if (id == "") id = UidOf(meta);
                else CheckUid(meta, id);
            }
            return ("GOOD", id == "" ? [] : [id]);
        }

        var info = Object(obj["info"], "UIGF info");
        string version = Read(info, "uigf_version");
        if (version == "") version = Read(info, "version");
        switch (version.TrimStart('v', 'V'))
        {
            case "4.0" or "4.1" or "4.2":
                if (obj.ContainsKey("list")) throw new InvalidDataException("UIGF v4 不接受根级 list。");
                var all = new HashSet<string>(StringComparer.Ordinal);
                foreach (var section in new[] { "hk4e", "hk4e_ugc" })
                {
                    if (!obj.ContainsKey(section)) continue;
                    var ids = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var account in ArrayOf(obj, section))
                    {
                        var id = UidOf(Object(account, section));
                        if (id == "" || !ids.Add(id)) throw new InvalidDataException("UIGF 原神 UID 缺失或重复。");
                        all.Add(id);
                    }
                }
                if (all.Count == 0) throw new InvalidDataException("文件内没有原神账号。");
                return ("UIGF", all.ToArray());
            case "2.2" or "2.3" or "2.4" or "3.0":
                if (!obj.ContainsKey("hk4e") && !obj.ContainsKey("hk4e_ugc") && UidOf(info) is { Length: > 0 } uid)
                    return ("UIGF", [uid]);
                throw new InvalidDataException("UIGF 旧版需要 info.uid 和根级 list。");
            default:
                throw new InvalidDataException("支持 GOOD v3 和 UIGF v2.2 至 v2.4、v3.0、v4.0 至 v4.2。");
        }
    }

    // Work on a detached snapshot. A late validation failure must never modify the live archive.
    public static ImportResult Import(string json, string uid, Archive? current = null)
    {
        var obj = Parse(json);
        var (format, ids) = Inspect(obj);
        if (string.IsNullOrEmpty(uid) && ids.Length == 1) uid = ids[0];
        if (!IsUid(uid)) throw new InvalidDataException("请选择或填写一个有效 UID。");
        if ((ids.Length > 0 && !ids.Contains(uid)) || (current is { Uid.Length: > 0 } && current.Uid != uid))
            throw new InvalidDataException("UID 与所选档案不符，未导入。");
        var data = new Archive { Uid = uid };
        if (current != null)
        {
            data.Timezone = current.Timezone;
            data.Lang = current.Lang;
            data.Good = (JsonObject)current.Good.DeepClone();
            data.Ugc = (JsonArray)current.Ugc.DeepClone();
            data.Wishes = [.. current.Wishes];
            data.Extras = current.Extras.ToDictionary(x => x.Key, x => x.Value.ToList(), StringComparer.Ordinal);
        }
        CheckUid(obj, uid);
        return format == "GOOD" ? ImportGood(obj, data) : ImportWishes(obj, data);
    }
}
