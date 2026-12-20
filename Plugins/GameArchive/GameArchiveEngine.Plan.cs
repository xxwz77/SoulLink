using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SoulLink.Services;

internal static partial class GameArchiveEngine
{
    private sealed record Catalog(Dictionary<string, string> Names, Dictionary<string, string> Items,
        Dictionary<string, int> Ranks, string[][] Families, Dictionary<string, Dictionary<string, int>[][]> Costs);

    private static readonly Lazy<Catalog> Tables = new(() =>
    {
        using var stream = typeof(GameArchiveEngine).Assembly.GetManifestResourceStream("SoulLink.GameArchiveCatalog.json")
            ?? throw new InvalidDataException("游戏档案数据表未随模块安装。");
        return JsonSerializer.Deserialize<Catalog>(stream, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("游戏档案数据表损坏。");
    });

    public static string[] CharacterKeys() => Tables.Value.Costs.Keys.ToArray();

    public static string[] MaterialKeys() => Tables.Value.Costs.Values.SelectMany(c => c)
        .SelectMany(c => c).SelectMany(c => c.Keys).Concat(Tables.Value.Families.SelectMany(f => f))
        .Concat(["HerosWit", "AdventurersExperience", "WanderersAdvice", "MysticEnhancementOre"])
        .Distinct(StringComparer.Ordinal).ToArray();

    public static string Name(string key) => key switch
    {
        "Traveler" => "旅行者",
        "TravelerAnemo" => "旅行者·风", "TravelerGeo" => "旅行者·岩", "TravelerElectro" => "旅行者·雷",
        "TravelerDendro" => "旅行者·草", "TravelerHydro" => "旅行者·水",
        "TravelerPyro" => "旅行者·火", "TravelerCryo" => "旅行者·冰",
        "flower" => "生之花", "plume" => "死之羽", "sands" => "时之沙", "goblet" => "空之杯", "circlet" => "理之冠",
        "atk" => "攻击力", "hp" => "生命值", "def" => "防御力",
        "atk_" => "攻击力百分比", "hp_" => "生命值百分比", "def_" => "防御力百分比",
        "eleMas" => "元素精通", "enerRech_" => "元素充能效率", "heal_" => "治疗加成",
        "critRate_" => "暴击率", "critDMG_" => "暴击伤害", "physical_dmg_" => "物理伤害加成",
        "anemo_dmg_" => "风元素伤害加成", "geo_dmg_" => "岩元素伤害加成",
        "electro_dmg_" => "雷元素伤害加成", "hydro_dmg_" => "水元素伤害加成",
        "pyro_dmg_" => "火元素伤害加成", "cryo_dmg_" => "冰元素伤害加成", "dendro_dmg_" => "草元素伤害加成",
        _ => Tables.Value.Names.GetValueOrDefault(key, key)
    };

    // Each stage records the cost to advance one step. GOOD stores base talents without constellation bonuses.
    public static Goal[] CharacterGoals(Archive data, string key, int ascension, int auto, int skill, int burst)
    {
        int[] targets = [ascension, auto, skill, burst];
        if (ascension is < 0 or > 6 || targets.Skip(1).Any(t => t is < 1 or > 10))
            throw new InvalidDataException("突破目标范围为 0 至 6，基础天赋目标范围为 1 至 10。");
        string costKey = key.StartsWith("Traveler", StringComparison.Ordinal) && key[^1] is 'F' or 'M' ? key[..^1] : key;
        if (!Tables.Value.Costs.TryGetValue(costKey, out var costs))
            throw new InvalidDataException("找不到该角色的突破和天赋数据。");
        var row = (data.Good["characters"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c => Read(c, "key") == key);
        int[] from = [0, 1, 1, 1];
        if (row != null)
        {
            from[0] = Integer(row, "ascension", 0, 6, 0);
            var talent = Object(row["talent"], "talent");
            string[] skills = ["auto", "skill", "burst"];
            for (int i = 0; i < 3; i++) from[i+1] = Math.Max(1, Integer(talent, skills[i], 0, 15));
        }
        // Include the prerequisite ascension even if the caller only requested a higher talent level.
        targets[0] = Math.Max(ascension, targets.Skip(1).Max() switch { 1 => 0, 2 => 2, <= 4 => 3, <= 6 => 4, <= 8 => 5, _ => 6 });
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < 4; i++)
        {
            var stages = costs[costs.Length == 2 && i > 0 ? 1 : i];
            for (int level = from[i] + 1; level <= targets[i]; level++)
            {
                int index = i == 0 ? level : level - 1;
                if (index >= stages.Length || stages[index].Count == 0)
                    throw new InvalidDataException("该角色缺少指定阶段的材料数据。");
                foreach (var (material, amount) in stages[index])
                    totals[material] = checked(totals.GetValueOrDefault(material) + amount);
            }
        }
        return totals.Select(pair => new Goal(pair.Key, pair.Value)).ToArray();
    }

    public static Gap[] Plan(Archive data, IEnumerable<Goal> goals)
    {
        var needs = new Dictionary<string, Goal>(StringComparer.Ordinal);
        foreach (var goal in goals)
        {
            if (string.IsNullOrWhiteSpace(goal.Key) || goal.Target < 0 || goal.ResinPerRun < 0
                || !double.IsFinite(goal.YieldPerRun) || goal.YieldPerRun < 0)
                throw new InvalidDataException("请检查材料目标数量、树脂和产出。");
            if (!needs.TryGetValue(goal.Key, out var old)) needs.Add(goal.Key, goal);
            else
            {
                if (old.ResinPerRun > 0 && goal.ResinPerRun > 0 &&
                    (old.ResinPerRun != goal.ResinPerRun || old.YieldPerRun != goal.YieldPerRun))
                    throw new InvalidDataException("同种材料存在不同的树脂消耗或产出。");
                if (goal.Target > int.MaxValue - old.Target) throw new InvalidDataException("材料总需求过大。");
                needs[goal.Key] = (old.ResinPerRun > 0 ? old : goal) with { Target = goal.Target + old.Target };
            }
        }
        if (data.Good["materials"] is not JsonObject bag)
            return needs.Values.Select(g => new Gap(g.Key, Name(g.Key), null, g.Target, 0, null, null)).ToArray();

        var stock = bag.ToDictionary(p => p.Key, p => Integer(bag, p.Key, 0, int.MaxValue), StringComparer.Ordinal);
        var craft = new Dictionary<string, int>(StringComparer.Ordinal);
        // Families are disjoint and ordered from lowest to highest. Reserve each tier's own demand
        // before converting the remainder. Carry units once only, including through unrequested tiers.
        foreach (var family in Tables.Value.Families)
        {
            int carry = 0;
            foreach (var key in family)
            {
                int have = stock.GetValueOrDefault(key);
                int target = needs.GetValueOrDefault(key)?.Target ?? 0;
                craft[key] = Math.Min(carry, Math.Max(0, target - have));
                carry = (int)(Math.Max(0L, (long)have + carry - target) / 3);
            }
        }
        return needs.Values.Select(g =>
        {
            int have = stock.GetValueOrDefault(g.Key);
            int made = craft.GetValueOrDefault(g.Key);
            int missing = Math.Max(0, g.Target - have - made);
            int? resin = missing == 0 ? 0 : null;
            if (g.ResinPerRun > 0 && g.YieldPerRun > 0)
            {
                double estimate = Math.Ceiling(missing / g.YieldPerRun) * g.ResinPerRun;
                if (estimate > int.MaxValue) throw new InvalidDataException("预计树脂数量超出范围。");
                resin = (int)estimate;
            }
            return new Gap(g.Key, Name(g.Key), have, g.Target, made, missing, resin);
        }).ToArray();
    }
}
