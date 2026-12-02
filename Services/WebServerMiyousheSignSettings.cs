using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static readonly object MiyousheSignSettingsGate = new();

    private static Task HandleMiyousheSignSettingsAsync(HttpListenerContext ctx, string account, string region,
        MiyousheApiRequest? request = null, CancellationToken activity = default)
    {
        var config = App.Config;
        var settings = config.Settings;
        object result;
        lock (MiyousheSignSettingsGate)
        {
            var games = MiyousheSignPreferences.Projects(settings, account, region).ToArray();
            var community = MiyousheCatalog.Community.Values.Where(task => task.Region == region).ToArray();
            if (request != null)
            {
                activity.ThrowIfCancellationRequested();
                TimeSpan time = default;
                if (request.signTime != null && (!TimeSpan.TryParseExact(request.signTime, @"hh\:mm",
                    CultureInfo.InvariantCulture, out time) || time >= TimeSpan.FromDays(1)))
                    return WriteJson(ctx, new { ok = false, error = "签到时间须为 00:00 至 23:59" }, 400);

                var allowed = games.Select(MiyousheSignPreferences.ProjectId)
                    .Concat(community.Select(task => task.Id + "@" + region)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (request.signProjects != null && request.signProjects.Any(id => !allowed.Contains(id)))
                    return WriteJson(ctx, new { ok = false, error = "包含当前区服不支持的签到项目" }, 400);

                if (request.globalSignEnabled.HasValue) settings.MiyousheSignEnabled = request.globalSignEnabled.Value;
                if (request.signTime != null)
                {
                    settings.MiyousheSignTime = time.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
                    settings.MiyousheSignHour = time.Hours;
                }
                if (request.accountSignEnabled.HasValue)
                    MiyousheSignPreferences.SaveAccountEnabled(settings, account, region, request.accountSignEnabled.Value);
                if (request.signProjects != null)
                    MiyousheSignPreferences.SaveProjects(settings, account, region,
                        request.signProjects.Distinct(StringComparer.OrdinalIgnoreCase));
                ConfigStore.Save(config);
            }

            var gameProjects = games.Select(game =>
            {
                string id = MiyousheSignPreferences.ProjectId(game);
                return new { id, name = MiyousheSignPreferences.ProjectLabel(game),
                    enabled = MiyousheSignPreferences.ProjectEnabled(settings, account, id), kind = "game", automatic = true };
            });
            var communityProjects = community.Select(task =>
            {
                string id = task.Id + "@" + region;
                return new { id, name = MiyousheSignPreferences.CommunityLabel(task),
                    enabled = MiyousheSignPreferences.CommunityEnabled(settings, account, region, id), kind = "community", automatic = false };
            });
            result = new
            {
                ok = true,
                account,
                region,
                globalEnabled = settings.MiyousheSignEnabled,
                accountEnabled = MiyousheSignPreferences.AccountEnabled(settings, account, region),
                time = MiyousheSignPreferences.TimeOfDay(settings).ToString(@"hh\:mm", CultureInfo.InvariantCulture),
                projects = gameProjects.Concat(communityProjects).ToArray()
            };
        }
        return WriteJson(ctx, result);
    }
}
