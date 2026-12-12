using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.RemoteProtocol;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static readonly JsonSerializerOptions MiyousheRequestJson = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static bool TryReadMiyousheRequest(string json, out MiyousheApiRequest? request)
    {
        request = null;
        try
        {
            using var body = JsonDocument.Parse(json);
            if (body.RootElement.ValueKind != JsonValueKind.Object) return false;

            // A target must have one unambiguous account and at most one explicit region.
            int accounts = 0;
            int regions = 0;
            HashSet<string> fields = new(StringComparer.OrdinalIgnoreCase);
            foreach (var field in body.RootElement.EnumerateObject())
            {
                if (!fields.Add(field.Name)) return false;
                if (field.Name.Equals("account", StringComparison.OrdinalIgnoreCase) ||
                    field.Name.Equals("user", StringComparison.OrdinalIgnoreCase))
                {
                    if (++accounts > 1 || field.Value.ValueKind != JsonValueKind.String) return false;
                }
                else if (field.Name.Equals("region", StringComparison.OrdinalIgnoreCase))
                {
                    if (++regions > 1 || field.Value.ValueKind != JsonValueKind.String) return false;
                }
            }
            request = body.RootElement.Deserialize<MiyousheApiRequest>(MiyousheRequestJson);
            return request != null;
        }
        catch (JsonException) { return false; }
    }

    private static bool IsHistoricalMoraPath(string path)
        => path is "/api/miyoushe/mora/summary" or "/api/miyoushe/mora/composition" or
            "/api/miyoushe/mora/rows" or "/api/miyoushe/mora/versions" or "/api/miyoushe/mora/classify";

    private static async Task<string> ResolveMiyousheRegionAsync(string account, string? requested, string? uid = null)
    {
        if (requested != null) return requested;
        if (!string.IsNullOrWhiteSpace(uid))
        {
            var roles = await MiyousheStore.Shared.QueryRolesAsync(account).ConfigureAwait(false);
            var role = roles.FirstOrDefault(item => string.Equals(item.GameUid, uid, StringComparison.Ordinal));
            if (role != null) return MiyousheService.RoleRegion(role);
        }

        string selected = MiyousheService.RegionFor(account);
        if (MiyousheModules.IsEnabled(selected)) return selected;
        string other = selected == "cn" ? "os" : "cn";
        return MiyousheModules.IsEnabled(other) ? other : selected;
    }

    private static async Task<HashSet<string>> MiyousheRoleUidsAsync(string account, string region, CancellationToken ct)
        => (await MiyousheStore.Shared.QueryRolesAsync(account, ct).ConfigureAwait(false))
            .Where(role => MiyousheService.MatchesRegion(role, region))
            .Select(role => role.GameUid).ToHashSet(StringComparer.Ordinal);

    private static async Task<MiyousheArchive> ReadMiyousheArchiveAsync(string account, string region,
        int limit, CancellationToken ct)
    {
        var store = MiyousheStore.Shared;
        var source = await store.QueryAsync(account, limit, ct).ConfigureAwait(false);
        var roles = source.Roles.Where(role => MiyousheService.MatchesRegion(role, region)).ToArray();
        var uids = roles.Select(role => role.GameUid).ToHashSet(StringComparer.Ordinal);
        return new(roles,
            source.Entries.Where(row => uids.Contains(row.GameUid)).ToArray(),
            source.Days.Where(row => uids.Contains(row.GameUid)).ToArray(),
            source.Months.Where(row => uids.Contains(row.GameUid)).ToArray(),
            source.Signs.Where(row => uids.Contains(row.GameUid)).ToArray(),
            await store.GetCredentialStateAsync(account, ct, region).ConfigureAwait(false));
    }

    private static async Task<IReadOnlyList<MiyoushePullStatus>> ReadMiyoushePullStatusesAsync(string region, CancellationToken ct)
    {
        var rows = new List<MiyoushePullStatus>();
        foreach (var group in MiyousheService.Statuses().GroupBy(status => status.Account, StringComparer.OrdinalIgnoreCase))
        {
            if (FindWebDataAccount(group.Key) is not { } account) continue;
            var uids = await MiyousheRoleUidsAsync(account.UserName, region, ct).ConfigureAwait(false);
            rows.AddRange(group.Where(status => uids.Contains(status.GameUid)));
        }
        return rows;
    }

    private static Task WriteMiyousheUnavailableAsync(HttpListenerContext ctx, string region)
        => WriteJson(ctx, new
        {
            ok = false,
            code = "module_disabled",
            error = region == "cn" ? "请在电脑端模块仓库启用米游社国服" : "请在电脑端模块仓库启用 HoYoLAB 国际服"
        }, 403);

    private static async Task WriteMiyousheSignLogsAsync(HttpListenerContext ctx, string account, string region)
    {
        string? batchId = ctx.Request.QueryString["batchId"];
        Guid batch = default;
        if (ctx.Request.QueryString.GetValues("batchId") is { Length: > 1 } ||
            (batchId != null && !Guid.TryParseExact(batchId, "N", out batch)))
        {
            await WriteJson(ctx, new { ok = false, error = "签到批次编号无效" }, 400);
            return;
        }

        int limit = int.TryParse(ctx.Request.QueryString["limit"], out int parsed) ? Math.Clamp(parsed, 1, 1000) : 100;
        var items = await MiyousheStore.Shared.QueryTasksAsync(account, limit, region: region,
            batchId: batchId == null ? null : batch.ToString("N")).ConfigureAwait(false);
        if (!MiyousheStore.Shared.IsHealthy)
        {
            await WriteJson(ctx, new { ok = false, error = "签到记录暂时无法读取" }, 503);
            return;
        }
        await WriteJson(ctx, new { ok = true, account, region, items }).ConfigureAwait(false);
    }

    private static async Task RunMiyousheSignAsync(HttpListenerContext ctx, string account, string region,
        MiyousheApiRequest request, CancellationToken moduleActivity)
    {
        var settings = await MiyousheSignPreferences.AccessAsync(account, region, null, moduleActivity).ConfigureAwait(false);
        var selected = settings.EnabledIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (request.loginRevision != null && request.loginRevision != settings.LoginRevision)
        {
            await WriteJson(ctx, new { ok = false, code = "sign_confirmation_changed", error = "登录账号已变化，请刷新并重新确认" }, 409);
            return;
        }
        if ((request.signProjects != null && !selected.SetEquals(request.signProjects)) ||
            (request.forumId != null && request.forumId != settings.ForumId))
        {
            await WriteJson(ctx, new { ok = false, code = "sign_confirmation_changed", error = "签到项目或讨论区已变更，请刷新并重新确认" }, 409);
            return;
        }
        if (settings.Projects.Any(p => p.Enabled && p.Community) &&
            (request.signProjects == null || request.forumId == null || string.IsNullOrWhiteSpace(request.loginRevision) ||
             selected.Contains("like@cn") && request.confirmLike != true))
        {
            await WriteJson(ctx, new { ok = false, code = "sign_confirmation_changed", error = "请登录后使用新版客户端确认酒馆项目和讨论区，点赞需单独确认" }, 409);
            return;
        }
        var batch = MiyousheBatchService.QueueManual(account, region, moduleActivity, settings);
        if (batch == null)
        {
            await WriteJson(ctx, new { ok = false, error = "该账号已有其他签到项目正在执行，请等待上一批结束" }, 409);
            return;
        }
        if (request.background == true)
        {
            await WriteJson(ctx, new { ok = true, accepted = true, batchId = batch.Id }).ConfigureAwait(false);
            return;
        }
        var items = await batch.Completion.ConfigureAwait(false);
        await WriteJson(ctx, new { ok = true, batchId = batch.Id, items }).ConfigureAwait(false);
    }
}
