using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace SoulLink.Services;

internal static partial class GameArchiveEngine
{
    public sealed record Equipment(Row Item, string Owner, string Slot, decimal? CritValue)
    {
        public string Text => $"{Item.Name}    {Item.Detail}" +
            (Slot == "" ? "" : CritValue.HasValue ? $"    双暴 {CritValue:0.##}" : "    双暴未知") + $"    {Item.Key}";
    }

    public sealed record Loadout(string Character, string Summary, string[] EquipmentLines, string[] WishLines);

    public sealed class EquipmentIndex
    {
        public Row[] Characters { get; }
        public Equipment[] Weapons { get; }
        public Equipment[] Artifacts { get; }
        public string[] Owners { get; }
        private readonly bool _hasWeapons, _hasArtifacts;
        private readonly ILookup<string, Wish> _pulls;

        public EquipmentIndex(Archive data)
        {
            Characters = Rows(data, "characters").OrderBy(c => c.Name).ToArray();
            _hasWeapons = data.Good.ContainsKey("weapons");
            _hasArtifacts = data.Good.ContainsKey("artifacts");
            Weapons = EquipmentRows(data, "weapons");
            Artifacts = EquipmentRows(data, "artifacts");
            Owners = Characters.Select(c => c.Key).Concat(Weapons.Concat(Artifacts).Select(e => e.Owner))
                .Where(k => k != "").Distinct(StringComparer.Ordinal).OrderBy(Name).ToArray();

            // Older exports may omit item_id. Only an unambiguous character name can then identify a pull.
            var aliases = Characters.SelectMany(c => new[] { (c.Name, c.Key), (c.Key, c.Key) })
                .GroupBy(p => p.Item1, StringComparer.Ordinal)
                .Where(g => g.Select(p => p.Item2).Distinct(StringComparer.Ordinal).Count() == 1)
                .ToDictionary(g => g.Key, g => g.First().Item2, StringComparer.Ordinal);
            string KeyOf(Wish w)
            {
                if (w.ItemId != "") return Tables.Value.Items.GetValueOrDefault(w.ItemId, "");
                if (w.ItemType is "武器" or "Weapon" || w.Name.Length == 0) return "";
                return aliases.GetValueOrDefault(w.Name, "");
            }
            _pulls = Ordered(data.Wishes).Reverse().ToLookup(KeyOf, StringComparer.Ordinal);
        }

        // GOOD stores Traveler equipment against a shared location, even on elemental forms.
        public static string Location(string key) => key switch
        {
            "TravelerF" or "TravelerM" => "Traveler",
            _ when key.StartsWith("Traveler", StringComparison.Ordinal) &&
                Tables.Value.Costs.ContainsKey(key.EndsWith('F') || key.EndsWith('M') ? key[..^1] : key) => "Traveler",
            _ => key
        };

        private static Equipment[] EquipmentRows(Archive data, string section)
        {
            if (data.Good[section] is not JsonArray list) return [];
            return list.Select(node =>
            {
                var row = Object(node, section);
                return new Equipment(Describe(row, section), Location(Read(row, "location")), Read(row, "slotKey"),
                    section == "artifacts" ? CritScore(row) : null);
            }).OrderBy(e => e.Item.Name).ToArray();
        }

        private static decimal? CritScore(JsonObject row)
        {
            if (row["substats"] is not JsonArray stats) return null;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            decimal score = 0;
            foreach (var node in stats)
            {
                var sub = Object(node, "substats");
                string key = Read(sub, "key");
                if (key == "") continue;
                // A duplicate or a main stat repeated as a substat is inconsistent, not an extra roll.
                if (!keys.Add(key) || key == Read(row, "mainStatKey")) return null;
                if (key is not ("critRate_" or "critDMG_")) continue;
                if (sub["value"] is not JsonValue value || !value.TryGetValue<decimal>(out var number)
                    || number <= 0 || number > 100) return null;
                score += key == "critRate_" ? 2 * number : number;
            }
            return keys.Count == 0 ? null : score;
        }

        public Loadout Details(string key)
        {
            string location = Location(key);
            var weapons = Weapons.Where(x => x.Owner == location).ToArray();
            var artifacts = Artifacts.Where(x => x.Owner == location).OrderBy(x => x.Slot).ToArray();
            var hero = Characters.FirstOrDefault(x => x.Key == key);
            var lines = new List<string>();
            if (weapons.Length == 0) lines.Add(_hasWeapons ? "武器  ·  暂无装备记录" : "尚未导入武器");
            else lines.AddRange(weapons.Select(x => $"武器  ·  {x.Text}"));
            if (artifacts.Length == 0) lines.Add(_hasArtifacts ? "圣遗物  ·  暂无装备记录" : "尚未导入圣遗物");
            else lines.AddRange(artifacts.Select(x => $"圣遗物  ·  {x.Text}"));
            var sets = artifacts.GroupBy(x => x.Item.Key).OrderByDescending(g => g.Count())
                .Select(g => $"{Name(g.Key)} × {g.Count()}");
            var summary = $"{Name(key)}  ·  {hero?.Detail ?? "未导入角色资料"}";
            bool conflict = weapons.Length > 1 || artifacts.Select(a => a.Slot).Distinct().Count() != artifacts.Length;
            if (conflict) summary += "  ·  同一位置有多件装备，请核对导入文件";
            if (artifacts.Length > 0) summary += Environment.NewLine + "套装件数  ·  " + string.Join("，", sets);
            if (!conflict && artifacts.Length == 5 && artifacts.All(x => x.CritValue.HasValue))
                summary += $"  ·  五件副词条双暴合计 {artifacts.Sum(x => x.CritValue):0.##}";
            var pulls = _pulls[key].Select(w =>
            {
                string pool = w.Pool switch
                {
                    "100" => "初行者推荐", "200" => "常驻", "301" => "角色活动",
                    "400" => "角色活动-2", "302" => "武器活动", "500" => "集录", _ => w.Pool
                };
                return $"{w.Time}    {pool}    {Name(key)}    记录 {w.Id}";
            }).ToArray();
            return new Loadout(key, summary, lines.ToArray(), pulls);
        }
    }
}
