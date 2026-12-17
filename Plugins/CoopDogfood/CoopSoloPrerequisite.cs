using System;
using System.Globalization;
using SoulLink.Services;

namespace SoulLink.Plugins.CoopDogfood;

internal static class CoopSoloPrerequisite
{
    internal static string? WaitingReason(string accountId, DateTime localTime)
    {
        if (!AccountStateCenter.IsSnapshotCurrent)
            return "正在等待数据中心刷新本账号的单人狗粮记录。";
        var state = AccountStateCenter.Get(accountId);
        var day = DogfoodRecordReader.CurrentBusinessDay(localTime).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
        return state is { DogfoodValid: true, DogfoodRoute: DogfoodEndingRoute.EndingA or DogfoodEndingRoute.EndingB } &&
            state.AccountId == accountId && state.DogfoodDate == day ? null :
            "本账号今日的单人狗粮尚未确认完成。完成后若仍在占位时段，将自动上线。";
    }
}
