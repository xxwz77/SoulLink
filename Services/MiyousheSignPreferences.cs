using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal static class MiyousheSignPreferences
{
    internal const string DomesticGenshin = "hk4e_cn@cn";
    private static readonly SemaphoreSlim SettingsGate = new(1, 1);
    internal sealed record Project(string Id, string Name, bool Enabled, bool Community);
    internal sealed record Options(bool GlobalEnabled, bool AccountEnabled, string Time, Project[] Projects, string? ForumId)
    {
        internal IEnumerable<string> EnabledIds => Projects.Where(p => p.Enabled).Select(p => p.Id);
        internal string LoginRevision { get; init; } = "";
        internal bool CommunityAuthorized { get; init; }
        internal bool SameSelection(Options other) => LoginRevision == other.LoginRevision &&
            ForumId == other.ForumId && EnabledIds.SequenceEqual(other.EnabledIds);
    }
    internal sealed record Changes(bool? GlobalEnabled = null, bool? AccountEnabled = null, string? Time = null,
        IReadOnlyList<string>? Projects = null, string? ForumId = null);

    internal static string ForumFor(AppSettings settings, string account)
        => settings.MiyousheAccountForums.TryGetValue(account, out var id) && MiyousheCatalog.Forums.ContainsKey(id)
            ? id : settings.MiyousheForumIds.FirstOrDefault(item => item != null && MiyousheCatalog.Forums.ContainsKey(item)) ?? "2";

    internal static Options Read(AppSettings settings, string account, string region)
    {
        var games = Projects(settings, account, region).Select(game =>
            new Project(ProjectId(game), ProjectLabel(game), ProjectEnabled(settings, account, ProjectId(game)), false));
        var tasks = MiyousheCatalog.Community.Values.Where(task => task.Region == region).Select(task =>
        {
            string id = task.Id + "@" + region;
            return new Project(id, CommunityLabel(task), CommunityEnabled(settings, account, region, id), true);
        });
        return new(settings.MiyousheSignEnabled, AccountEnabled(settings, account, region),
            TimeOfDay(settings).ToString(@"hh\:mm", CultureInfo.InvariantCulture), games.Concat(tasks).ToArray(),
            region == "cn" ? ForumFor(settings, account) : null);
    }

    // 所有入口按字段更新。只改当前账号的项目时，保留其他设备刚调整的全局时间与开关。
    internal static async Task<Options> AccessAsync(string account, string region, Changes? changes, CancellationToken ct)
    {
        await SettingsGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var config = App.Config;
            var settings = config.Settings;
            if (region is not ("cn" or "os") || !AccountScope.Accounts(config).Any(a =>
                string.Equals(a.UserName, account, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("账号或区服已不可用，请刷新。");
            var credential = await MiyousheCredentialStore.LoadAsync(account, region, ct).ConfigureAwait(false);
            var current = Read(settings, account, region) with
            {
                LoginRevision = credential?.Revision ?? "",
                CommunityAuthorized = credential?.HasCommunitySession == true
            };
            if (changes == null || changes == new Changes()) return current;
            TimeOnly time = default;
            if (changes.Time != null && !TimeOnly.TryParseExact(changes.Time, "HH:mm", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out time))
                throw new ArgumentException("签到时间须为 00:00 至 23:59");
            if (changes.ForumId != null && (region != "cn" || !MiyousheCatalog.Forums.ContainsKey(changes.ForumId)))
                throw new ArgumentException("请选择有效的国服讨论区");
            var allowed = current.Projects.Select(item => item.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (changes.Projects?.Any(id => !allowed.Contains(id)) == true)
                throw new ArgumentException("包含当前区服不支持的签到项目");

            var previous = (settings.MiyousheSignEnabled, settings.MiyousheSignTime, settings.MiyousheSignHour,
                settings.MiyousheRegionalSignAccounts, settings.MiyousheRegionalSignProjects,
                settings.MiyousheAccountForums, settings.MiyousheExcludedTasks);
            if (changes.GlobalEnabled is bool global) settings.MiyousheSignEnabled = global;
            if (changes.Time != null)
            {
                settings.MiyousheSignTime = changes.Time;
                settings.MiyousheSignHour = time.Hour;
            }
            if (changes.AccountEnabled is bool enabled) SaveAccountEnabled(settings, account, region, enabled);
            if (changes.Projects != null)
            {
                // 旧版手动排除优先，只有用户明确重新勾选后才解除该项排除。
                var excluded = new HashSet<string>(settings.MiyousheExcludedTasks, StringComparer.OrdinalIgnoreCase);
                foreach (string id in changes.Projects)
                    excluded.Remove(account + "|" + id);
                settings.MiyousheExcludedTasks = excluded;
                SaveProjects(settings, account, region, allowed.Where(id => changes.Projects.Contains(id, StringComparer.OrdinalIgnoreCase)));
            }
            if (changes.ForumId != null)
                settings.MiyousheAccountForums = new(settings.MiyousheAccountForums, StringComparer.OrdinalIgnoreCase)
                    { [account] = changes.ForumId };
            try { await ConfigStore.SaveConfirmedAsync(config).ConfigureAwait(false); }
            catch
            {
                (settings.MiyousheSignEnabled, settings.MiyousheSignTime, settings.MiyousheSignHour,
                    settings.MiyousheRegionalSignAccounts, settings.MiyousheRegionalSignProjects,
                    settings.MiyousheAccountForums, settings.MiyousheExcludedTasks) = previous;
                throw;
            }
            return Read(settings, account, region) with
            {
                LoginRevision = current.LoginRevision,
                CommunityAuthorized = current.CommunityAuthorized
            };
        }
        finally { SettingsGate.Release(); }
    }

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
