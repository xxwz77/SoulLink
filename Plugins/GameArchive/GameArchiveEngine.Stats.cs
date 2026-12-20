using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SoulLink.Services;

internal static partial class GameArchiveEngine
{
    private static string SharedPool(string type) => type == "400" ? "301" : type;

    public static PoolStats[] Summarize(Archive data) => data.Wishes.GroupBy(w => SharedPool(w.Pool))
        .OrderBy(g => g.Key, StringComparer.Ordinal).Select(group =>
        {
            var (name, limit) = group.Key switch
            {
                "100" => ("初行者推荐祈愿", 0),
                "200" => ("常驻祈愿", 90),
                "301" => ("角色活动祈愿", 90),
                "302" => ("武器活动祈愿", 80),
                "500" => ("集录祈愿", 90),
                _ => ("未知祈愿", 0)
            };
            int five = 0, four = 0, unknown = 0, since = 0, intervals = 0, sum = 0;
            bool anchored = false;
            string last = "";
            foreach (var w in Ordered(group))
            {
                if (w.Rank == 0)
                {
                    unknown++;
                    anchored = false;
                    since = -1;
                    continue;
                }
                if (since >= 0) since++;
                if (w.Rank == 4) four++;
                if (w.Rank != 5) continue;
                // The oldest records may be incomplete. Average only observed five-star intervals.
                if (anchored) { sum += since; intervals++; }
                anchored = true;
                five++;
                since = 0;
                last = w.Name.Length > 0 ? w.Name : w.ItemId;
            }
            return new PoolStats(group.Key, name, group.Count(), five, four, since, limit,
                intervals == 0 ? 0 : Math.Round((double)sum / intervals, 2), last, unknown);
        }).ToArray();

    public static string Share(Archive data)
    {
        var lines = new List<string> { $"游戏档案 · 祈愿统计（已记录 {data.Wishes.Count} 抽）" };
        foreach (var p in Summarize(data))
        {
            string text = $"{p.Name} {p.Total} 抽 · 五星 {p.Five} · 四星 {p.Four}";
            if (p.Unknown > 0) text += $" · 星级未知 {p.Unknown}";
            if (p.Limit > 0 && p.Pity >= 0) text += $" · 已垫 {p.Pity} 抽";
            if (p.Average > 0) text += $" · 五星平均间隔 {p.Average:0.##} 抽";
            lines.Add(text);
        }
        if (data.Ugc.Count > 0) lines.Add($"千星奇域 {data.Ugc.Count} 条");
        lines.Add("统计仅基于已导入记录，历史缺失会影响结果。");
        return string.Join(Environment.NewLine, lines);
    }

    // Character event wishes only. Approximate soft pity starts at 74, no Capturing Radiance.
    // Each arrival is counted once, yielding the cumulative probability of at least k copies.
    public static Prediction[] Predict(int pulls, int pity, bool guaranteed, int targets)
    {
        if (pulls is < 0 or > 2520 || pity is < 0 or > 89 || targets is < 1 or > 14)
            throw new InvalidDataException("角色活动祈愿可估算 0 至 2520 抽、0 至 89 垫抽、1 至 14 个目标。");
        double[] states = new double[targets * 180], next = new double[targets * 180], reached = new double[targets];
        states[pity + (guaranteed ? 90 : 0)] = 1;
        for (int draw = 0; draw < Math.Min(pulls, targets * 180); draw++)
        {
            Array.Clear(next);
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i] == 0) continue;
                int k = i / 180, current = i % 90;
                double rate = Math.Min(1, 0.006 + 0.06 * Math.Max(0, current + 1 - 73));
                if (rate < 1) next[i + 1] += states[i] * (1 - rate);
                double hit = states[i] * rate;
                if (i % 180 < 90)
                {
                    hit *= 0.5;
                    next[k * 180 + 90] += hit;
                }
                reached[k] += hit;
                if (k + 1 < targets) next[(k + 1) * 180] += hit;
            }
            (states, next) = (next, states);
        }
        return Enumerable.Range(1, targets).Select(k =>
        {
            int worst = k * 180 - pity - (guaranteed ? 90 : 0);
            return new Prediction(k, pulls >= worst ? 1 : Math.Clamp(reached[k - 1], 0, 1), worst);
        }).ToArray();
    }
}
