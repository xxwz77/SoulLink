using System;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static async Task<object> ApiBgiRunLogAsync(HttpListenerContext ctx)
    {
        var q = ctx.Request.QueryString;
        string? runId = q["runId"], routeId = q["routeId"], day = q["day"];
        if (ctx.Request.HttpMethod != "GET" || q.GetValues("user") is not [var requestedUser] ||
            FindWebDataAccount(requestedUser) is not { UserName: var user, Id: var accountId } ||
            string.IsNullOrWhiteSpace(runId) || runId.Length > 4096 || routeId is { Length: 0 or > 8192 } ||
            !DateTime.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            date.Year is < 2000 or > 2999)
            return new { ok = false, error = "请指定账号、运行 ID 和有效日志日期" };

        string file = "better-genshin-impact" + date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log";
        if (q["srcFile"] is string requested && !string.Equals(file, requested, StringComparison.Ordinal))
            return new { ok = false, error = "文件来源与日期不符" };
        if (!int.TryParse(q["offset"] ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out int offset) || offset > 1000000 ||
            !int.TryParse(q["limit"] ?? "100", NumberStyles.None, CultureInfo.InvariantCulture, out int limit) || limit is < 1 or > 200)
            return new { ok = false, error = "分页参数超出范围" };

        string scope = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { accountId, user, runId, routeId, day })));
        RunRecordStore.RunLogCursor? after = null;
        if (q.GetValues("after") is { } values &&
            (values is not [var cursor] || offset != 0 || !TryReadRunLogCursor(cursor, scope, out after)))
            return new { ok = false, error = "日志分页游标无效，请重新打开日志" };
        var page = await RunRecordStore.ReadRunLogAsync(user, runId, routeId, day!, file,
            new DateTimeOffset(date).ToUnixTimeMilliseconds(), new DateTimeOffset(date.AddDays(1)).ToUnixTimeMilliseconds(),
            offset, limit, after).ConfigureAwait(false);
        if (!IsWebDataAccountCurrent(user, accountId))
            return new { ok = false, error = "账号已不在当前管理范围内" };
        if (page == null) return new { ok = false, error = "日志索引暂不可用" };
        string? nextCursor = page.Next == null ? null : Convert.ToBase64String(
            JsonSerializer.SerializeToUtf8Bytes(new RunLogCursorToken(scope, page.Next)));
        return new { ok = true, items = page.Items, hasMore = page.Next != null, nextCursor };
    }

    private sealed record RunLogCursorToken(string Scope, RunRecordStore.RunLogCursor Position);

    private static bool TryReadRunLogCursor(string value, string scope, out RunRecordStore.RunLogCursor? after)
    {
        after = null;
        if (value.Length is 0 or > 2048) return false;
        try
        {
            var token = JsonSerializer.Deserialize<RunLogCursorToken>(Convert.FromBase64String(value));
            if (token?.Scope != scope || token.Position is not
                { TimestampMs: >= 0, ChunkOffset: >= 0, LineOffset: >= 0, RawId.Length: > 0 and <= 512 } position)
                return false;
            after = position;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return false;
        }
    }
}
