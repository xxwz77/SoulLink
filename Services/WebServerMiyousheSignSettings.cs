using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static async Task HandleMiyousheSignSettingsAsync(HttpListenerContext ctx, string account, string region,
        MiyousheApiRequest? request = null, CancellationToken activity = default)
    {
        MiyousheSignPreferences.Options settings;
        try
        {
            var changes = request == null ? null : new MiyousheSignPreferences.Changes(request.globalSignEnabled,
                request.accountSignEnabled, request.signTime, request.signProjects, request.forumId);
            settings = await MiyousheSignPreferences.AccessAsync(account, region, changes, activity).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            await WriteJson(ctx, new { ok = false, error = ex.Message }, 400);
            return;
        }
        catch (Exception) when (!activity.IsCancellationRequested)
        {
            await WriteJson(ctx, new { ok = false, error = "签到设置读写失败，请刷新后重试" }, 503);
            return;
        }
        await WriteJson(ctx, new
        {
            ok = true, account, region, globalEnabled = settings.GlobalEnabled, accountEnabled = settings.AccountEnabled,
            time = settings.Time, forumId = settings.ForumId, manualSignConfirmationRequired = true,
            loginRevision = settings.LoginRevision, communityAuthorized = settings.CommunityAuthorized,
            forums = MiyousheCatalog.Forums.Where(_ => region == "cn").Select(item => new { id = item.Key, name = item.Value.Name }),
            projects = settings.Projects.Select(p => new
            {
                id = p.Id, name = p.Name, enabled = p.Enabled, kind = p.Community ? "community" : "game", automatic = !p.Community
            })
        }).ConfigureAwait(false);
    }
}
