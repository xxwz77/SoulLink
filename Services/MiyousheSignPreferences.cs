using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class MiyousheSignPreferences
{
    internal const string DomesticGenshin = "hk4e_cn@cn";

    internal static string RegionFor(AppSettings settings, string account)
        => settings.MiyousheAccountRegions.TryGetValue(account, out var value) && value == "os" ? "os" : "cn";

    internal static bool AccountEnabled(AppSettings settings, string account, string? region = null)
    {
        region ??= RegionFor(settings, account);
        return settings.MiyousheRegionalSignAccounts.TryGetValue(RegionalKey(account, region), out bool enabled)
            ? enabled : !settings.MiyousheSignAccounts.TryGetValue(account, out enabled) || enabled;
    }

    internal static void SaveAccountEnabled(AppSettings settings, string account, string region, bool enabled)
        => settings.MiyousheRegionalSignAccounts = new(settings.MiyousheRegionalSignAccounts, StringComparer.OrdinalIgnoreCase)
        {
            [RegionalKey(account, region)] = enabled
        };

    internal static void SaveProjects(AppSettings settings, string account, string region, IEnumerable<string> selected)
        => settings.MiyousheRegionalSignProjects = new(settings.MiyousheRegionalSignProjects, StringComparer.OrdinalIgnoreCase)
        {
            [RegionalKey(account, region)] = selected.ToArray()
        };

    private static string RegionalKey(string account, string region) => region + ":" + account;

    internal static string ProjectId(MiyousheGameProfile game) => game.GameBiz + "@" + game.Region;

    internal static IEnumerable<MiyousheGameProfile> Projects(AppSettings settings, string account, string? region = null)
        => MiyousheCatalog.ForRegion(region ?? RegionFor(settings, account))
            .Where(game => ProjectId(game) == DomesticGenshin || (game.ActVerified && game.ActId.Length > 0));

    internal static bool ProjectEnabled(AppSettings settings, string account, string id)
    {
        string region = id.EndsWith("@os", StringComparison.OrdinalIgnoreCase) ? "os" : "cn";
        if (settings.MiyousheRegionalSignProjects.TryGetValue(RegionalKey(account, region), out var selected)
            || settings.MiyousheSignProjects.TryGetValue(account, out selected))
            return selected.Contains(id, StringComparer.OrdinalIgnoreCase);
        if (settings.MiyousheExcludedTasks.Contains(account + "|" + id)) return false;
        return id == DomesticGenshin
            || (settings.MiyousheTaskEnabled.TryGetValue(id, out bool enabled) && enabled);
    }

    internal static bool CommunityEnabled(AppSettings settings, string account, string region, string id)
    {
        if (settings.MiyousheExcludedTasks.Contains(account + "|" + id)) return false;
        if (settings.MiyousheRegionalSignProjects.TryGetValue(RegionalKey(account, region), out var selected))
            return selected.Contains(id, StringComparer.OrdinalIgnoreCase);
        return settings.MiyousheTaskEnabled.TryGetValue(id, out bool enabled) && enabled;
    }

    internal static string CommunityLabel(MiyousheCommunityProfile task) => task.Id switch
    {
        "forum" => "酒馆 · 讨论区签到",
        "read" => "酒馆 · 浏览帖子",
        "like" => "酒馆 · 点赞",
        "share" => "酒馆 · 分享帖子",
        _ => task.Id
    };

    internal static TimeSpan TimeOfDay(AppSettings settings)
    {
        if (TimeSpan.TryParse(settings.MiyousheSignTime, CultureInfo.InvariantCulture, out var time)
            && time >= TimeSpan.Zero && time < TimeSpan.FromDays(1))
            return time;
        return TimeSpan.FromHours(Math.Clamp(settings.MiyousheSignHour, 0, 23));
    }

    internal static string ProjectLabel(MiyousheGameProfile game) => game.SignGame switch
    {
        "hk4e" => "原神",
        "hkrpg" => "崩坏：星穹铁道",
        "bh3" => "崩坏3",
        "bh2" => "崩坏学园2",
        "zzz" => "绝区零",
        _ => game.SignGame
    };
}
