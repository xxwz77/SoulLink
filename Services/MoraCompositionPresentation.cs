using System;
using System.Collections.Generic;
using System.Linq;

namespace SoulLink.Services;

internal static class MoraCompositionPresentation
{
    internal sealed record Part(DailyMoraLedger.IncomeKind Kind, string Label, string Summary, string Share,
        double Progress, string TierDetails);
    internal sealed record Entry(string Time, string Source, string Amount);

    private static readonly string[] Labels =
        ["精英怪", "小怪", "宝箱", "罐子收益", "日常奖励", "狗粮收益", "体力收益", "其他收益"];

    internal static (Part[] Parts, string[] Notes) Breakdown(DailyMoraLedger.Composition composition)
    {
        var total = composition.Total;
        decimal gap = total is { IsPartial: false } ? (decimal)total.Amount - composition.RecordedAmount : 0;
        string eliteTiers = string.Join("  ", composition.EliteTiers.Select(tier => $"{tier.Value}×{tier.RecordCount}"));
        var parts = composition.Parts
            .Where(part => part.Kind != DailyMoraLedger.IncomeKind.Unknown)
            .OrderBy(part => part.Kind switch
            {
                DailyMoraLedger.IncomeKind.Jar => DailyMoraLedger.IncomeKind.Chest,
                DailyMoraLedger.IncomeKind.Chest => DailyMoraLedger.IncomeKind.Jar,
                _ => part.Kind
            })
            .Select(part => FormatPart(part, total?.Amount ?? 0,
                part.Kind == DailyMoraLedger.IncomeKind.Other ? Math.Max(0, gap) : 0,
                part.Kind == DailyMoraLedger.IncomeKind.Elite ? eliteTiers : "")).ToArray();

        var notes = new List<string>();
        var unknown = composition.Parts.Single(part => part.Kind == DailyMoraLedger.IncomeKind.Unknown);
        if (unknown.RecordCount > 0) notes.Add($"未分类 {unknown.Amount:N0} 摩拉 · {unknown.RecordCount:N0} 条");
        if (composition.MissingAmountCount > 0) notes.Add($"{composition.MissingAmountCount:N0} 条流水缺少金额");
        if (gap > 0) notes.Add($"其他收益含札记汇总差额 {gap:N0} 摩拉，暂无对应流水明细");
        if (gap < 0) notes.Add($"本地流水比札记汇总多 {-gap:N0} 摩拉");
        return (parts, notes.ToArray());
    }

    private static Part FormatPart(DailyMoraLedger.IncomePart part, long total, decimal extraAmount, string eliteTiers)
    {
        decimal amount = part.Amount + extraAmount;
        double share = total > 0 ? 100.0 * (double)amount / total : 0;
        string count = part.MonsterDailyLimit is int limit
            ? $"{part.MonsterCount:N0} 只" + (part.MonsterCountInvalid ? $"（数据错误，日上限 {limit:N0} 只）" : "")
            : $"{part.RecordCount:N0} 条";
        return new(part.Kind, Labels[(int)part.Kind], $"{amount:N0} 摩拉 · {count}",
            total > 0 ? $"{share:N2}%" : "—", Math.Clamp(share, 0, 100), eliteTiers);
    }

    internal static Entry[] Sources(DailyMoraLedger.Composition composition)
        => composition.Entries.Select(entry => new Entry(
            DateTimeOffset.FromUnixTimeMilliseconds(entry.TimeMs).LocalDateTime.ToString("MM-dd HH:mm"),
            entry.Kind switch
            {
                DailyMoraLedger.IncomeKind.DailyReward => $"日常奖励 · {entry.Action}",
                DailyMoraLedger.IncomeKind.Dogfood => $"狗粮收益 · {entry.Action}",
                DailyMoraLedger.IncomeKind.ResinReward => $"体力收益 · {entry.Action}",
                DailyMoraLedger.IncomeKind.Jar when entry.RouteName != null => $"罐子收益 · {entry.RouteName}",
                _ => entry.Action.Length == 0 ? "来源缺失" : entry.Action
            },
            entry.Amount is long amount ? $"{amount:N0} 摩拉" : "金额缺失")).ToArray();
}
