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
        string eliteTiers = string.Join("  ", composition.EliteTiers.Select(tier => $"{tier.Value}×{tier.RecordCount}"));
        var parts = composition.Parts
            .Where(part => part.Kind != DailyMoraLedger.IncomeKind.Unknown)
            .OrderBy(part => part.Kind switch
            {
                DailyMoraLedger.IncomeKind.Jar => DailyMoraLedger.IncomeKind.Chest,
                DailyMoraLedger.IncomeKind.Chest => DailyMoraLedger.IncomeKind.Jar,
                _ => part.Kind
            })
            .Select(part => FormatPart(part, composition.RecordedAmount,
                part.Kind == DailyMoraLedger.IncomeKind.Elite ? eliteTiers : "")).ToArray();

        var notes = new List<string>();
        if (composition.Entries.Count > 0) notes.Add($"业务日明细 {composition.RecordedAmount:N0} 摩拉");
        var unknown = composition.Parts.Single(part => part.Kind == DailyMoraLedger.IncomeKind.Unknown);
        if (unknown.RecordCount > 0) notes.Add($"未分类 {unknown.Amount:N0} 摩拉 · {unknown.RecordCount:N0} 条");
        if (composition.MissingAmountCount > 0) notes.Add($"{composition.MissingAmountCount:N0} 条流水缺少金额");
        if (composition.Total is { IsPartial: false } total)
        {
            notes.Add(NaturalDayNote(new(total.Amount, composition.NaturalDayDetails)));
        }
        return (parts, notes.ToArray());
    }

    internal static string NaturalDayNote(DailyMoraLedger.DiaryReconciliation reconciliation)
    {
        if (reconciliation.Details is not { } detail) return "暂无可与札记核对的北京时间自然日明细";
        decimal gap = (decimal)detail.Amount - reconciliation.Total;
        string difference = gap > 0 ? $"，比札记多 {gap:N0}" : gap < 0 ? $"，比札记少 {-gap:N0}" : "，与札记一致";
        string amountsMissing = detail.MissingAmountCount > 0 ? $"（{detail.MissingAmountCount:N0} 条缺少金额，按已知金额核对）" : "";
        return $"北京时间自然日明细 {detail.Amount:N0} 摩拉 · {detail.RecordCount:N0} 条{difference}{amountsMissing}";
    }

    private static Part FormatPart(DailyMoraLedger.IncomePart part, long total, string eliteTiers)
    {
        double share = total > 0 ? 100.0 * part.Amount / total : 0;
        string count = part.MonsterDailyLimit is int limit
            ? $"{part.MonsterCount:N0} 只" + (part.MonsterCountInvalid ? $"（数据错误，日上限 {limit:N0} 只）" : "")
            : $"{part.RecordCount:N0} 条";
        return new(part.Kind, Labels[(int)part.Kind], $"{part.Amount:N0} 摩拉 · {count}",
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
