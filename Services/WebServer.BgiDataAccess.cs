using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static Account? FindWebDataAccount(string? user)
    {
        if (string.IsNullOrWhiteSpace(user) || user.Length > 256) return null;
        var matches = AccountScope.Accounts().Where(account =>
            string.Equals(account.UserName, user.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static Account? FindBgiDataAccount(string? user, string? profile)
    {
        if (profile == null) return FindWebDataAccount(user);
        if (string.IsNullOrWhiteSpace(user) || profile.Length is 0 or > 128) return null;
        return AccountScope.Accounts().FirstOrDefault(account => account.Id == profile &&
            string.Equals(account.UserName, user.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static Account? FindBgiDataAccount(HttpListenerContext ctx)
        => FindBgiDataAccount(ctx.Request.QueryString["user"], ctx.Request.QueryString["profile"]);

    private static bool IsWebDataAccountCurrent(string user, string accountId)
        => FindBgiDataAccount(user, accountId) != null;

    private static string BgiRecordAccount(string user, string accountId)
        => LanAgentHost.IsPaired(accountId) ? LanAgentLogs.RecordAccount(accountId) : user;

    private static Account? FindBgiRecordAccount(string key)
    {
        if (!key.StartsWith("lan:", StringComparison.OrdinalIgnoreCase))
        {
            var account = FindWebDataAccount(key);
            return AccountScope.IsLanAgentPaired(account) ? null : account;
        }

        return AccountScope.Accounts().FirstOrDefault(account => AccountScope.IsLanAgentPaired(account)
            && string.Equals(LanAgentLogs.RecordAccount(account.Id), key, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsMiyousheWriteAuthorized(HttpListenerContext ctx)
    {
        var request = ctx.Request;
        return EditorSameOrigin(ctx) || request.Headers["Origin"] == null &&
            request.Headers["Sec-Fetch-Site"] == null && HasAuthCookie(ctx) &&
            string.Equals(request.ContentType?.Split(';', 2)[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task HandleBgiIngestRescanAsync(HttpListenerContext ctx)
    {
        ctx.Response.Headers["Cache-Control"] = "no-store";
        if (!IsAuthorized(ctx))
        {
            await WriteJson(ctx, new { ok = false, error = "未登录" }, 401);
            return;
        }
        if (ctx.Request.HttpMethod != "POST")
        {
            ctx.Response.Headers["Allow"] = "POST";
            await WriteJson(ctx, new { ok = false, error = "请求方法错误" }, 405);
            return;
        }
        if (!EditorSameOrigin(ctx))
        {
            await WriteJson(ctx, new { ok = false, error = "须从同源页面操作" }, 403);
            return;
        }
        var query = ctx.Request.QueryString;
        if (ctx.Request.HasEntityBody || query.Count != 1 || query.GetValues("user") is not [var user] ||
            FindWebDataAccount(user) is not { } account)
        {
            await WriteJson(ctx, new { ok = false, error = "请指定一个有效的本机账号" }, 400);
            return;
        }
        BgiLogCenter.ForceFullRescan(account.Id);
        await WriteJson(ctx, new { ok = true, rescan = account.UserName });
    }
}
