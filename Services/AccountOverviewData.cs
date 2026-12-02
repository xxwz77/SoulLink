using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class AccountOverviewData
{
    internal sealed record Dogfood(string? Route, long? Exp, long? Mora)
    {
        internal string RouteLabel => Route switch
        {
            "A" => "A · 联机",
            "B" => "B · 自跑",
            _ => "—"
        };
    }

    internal sealed record Diary(long? Primogems, DailyMoraLedger.Total? Mora, long? EliteKills, long? MinionKills)
    {
        internal static Diary FromComposition(DailyMoraLedger.Composition composition)
        {
            long? Count(DailyMoraLedger.IncomeKind kind) =>
                composition.Entries.Count > 0 &&
                composition.Parts.FirstOrDefault(part => part.Kind == kind) is { MonsterCountInvalid: false } part
                    ? part.MonsterCount
                    : null;

            return new(composition.Primogems, composition.Total,
                Count(DailyMoraLedger.IncomeKind.Elite), Count(DailyMoraLedger.IncomeKind.Minion));
        }
    }

    internal static (string Account, string Role) DiaryKey(Account account)
        => (account.UserName, MiyousheService.GetDefaultRole(account.UserName));

    internal static Dogfood ReadDogfood(AccountState? state, DateTime day)
    {
        var ending = state?.DogfoodRecords.FirstOrDefault(record => record.BusinessDay == day)?.Route;
        var totals = state?.CollectedBusinessDogfood;
        return new(ending switch
        {
            DogfoodEndingRoute.EndingA => "A",
            DogfoodEndingRoute.EndingB => "B",
            _ => null
        }, totals?.Day == day && totals.Exp > 0 ? totals.Exp : null,
           totals?.Day == day && totals.Mora > 0 ? totals.Mora : null);
    }

    internal static object ForSession(AccountState? state, DateTime day, Diary? diary)
    {
        var dogfood = ReadDogfood(state, day);
        return new
        {
            day = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            dogfoodRoute = dogfood.Route,
            dogfoodExp = dogfood.Exp,
            dogfoodMora = dogfood.Mora,
            eliteKills = diary?.EliteKills,
            minionKills = diary?.MinionKills,
            primogems = diary?.Primogems,
            moraIncome = diary?.Mora?.Amount,
            moraPartial = diary?.Mora?.IsPartial == true
        };
    }

    internal static async Task<IReadOnlyDictionary<(string Account, string Role), Diary>> ReadDiaryAsync(
        (string Account, string Role)[] keys, DateTime day)
    {
        if (keys.Length == 0) return new Dictionary<(string Account, string Role), Diary>();
        try
        {
            var compositions = await DailyMoraLedger.QueryDiaryCompositionsAsync(keys, day).ConfigureAwait(false);
            if (compositions != null)
                return compositions.ToDictionary(row => row.Key, row => Diary.FromComposition(row.Value));
        }
        catch (Exception ex) { LogBus.Warn("总览今日收益读取失败", ex.GetType().Name); }
        return new Dictionary<(string Account, string Role), Diary>();
    }
}
