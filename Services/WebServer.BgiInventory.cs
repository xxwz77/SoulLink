using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using static SoulLink.Services.BgiDataCenter;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static readonly JsonSerializerOptions InventoryJson = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<byte[]?> InventoryCatalog = new(LoadInventoryCatalog);
    private const int InventoryWriteBodyLimit = 4096;

    private static async Task HandleBgiInventoryAsync(HttpListenerContext ctx, string path, string method)
    {
        ctx.Response.Headers["Cache-Control"] = "no-store";
        try
        {
            if (!IsAuthorized(ctx)) throw new InventoryFault(401, "未登录");
            bool retention = path == "/api/bgi/inventory/retention";
            bool clear = path == "/api/bgi/inventory/clear";
            bool write = retention || clear || path == "/api/bgi/inventory/follow";
            if (method != (write ? "POST" : "GET")) throw new InventoryFault(405, "请求方法错误");
            var request = ctx.Request;
            if (write)
            {
                if (!EditorSameOrigin(ctx)) throw new InventoryFault(403, "须从同源页面修改背包设置");
                if (!string.Equals(request.ContentType?.Split(';', 2)[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase) ||
                    !request.HasEntityBody || request.ContentLength64 > InventoryWriteBodyLimit || request.QueryString.Count != 0)
                    throw new InventoryFault(400, "须提交有效的背包请求");
                var bytes = new byte[InventoryWriteBodyLimit + 1];
                int size = await request.InputStream.ReadAtLeastAsync(bytes, bytes.Length, false).ConfigureAwait(false);
                if (size is 0 or > InventoryWriteBodyLimit) throw new InventoryFault(400, "背包请求长度无效");
                if (clear)
                {
                    var requestScope = ReadInventoryClearRequest(bytes.AsMemory(0, size));
                    await ClearInventoryScansAsync(requestScope.User, requestScope.Profile, requestScope.Token,
                        requestScope.Confirmed).ConfigureAwait(false);
                    await WriteJson(ctx, new { ok = true });
                    return;
                }
                if (retention)
                {
                    var update = ReadInventoryRetentionUpdate(bytes.AsMemory(0, size));
                    var period = await SetInventoryRetentionAsync(update.User, update.Profile, update.Period, update.Confirmed).ConfigureAwait(false);
                    await WriteJson(ctx, new { ok = true, retention = period });
                    return;
                }
                var (user, category, name, followed) = ReadInventoryFollow(bytes.AsMemory(0, size));
                var items = await SetInventoryFollowAsync(user, category, name, followed).ConfigureAwait(false);
                await WriteJson(ctx, JsonSerializer.SerializeToElement(new { ok = true, followed = items }, InventoryJson));
                return;
            }

            if (request.HasEntityBody) throw new InventoryFault(400, "读取请求不接受正文");
            if (path == "/api/bgi/inventory/catalog")
            {
                await WriteInventoryCatalogAsync(ctx).ConfigureAwait(false);
                return;
            }
            string account = InventoryQuery(request, "user", 128, required: true)!;
            if (path == "/api/bgi/inventory/history")
            {
                var points = GetInventoryHistory(account, InventoryQuery(request, "profile", 255, required: true)!,
                    InventoryQuery(request, "category", 120, required: true)!, InventoryQuery(request, "name", 160, required: true)!);
                await WriteJson(ctx, JsonSerializer.SerializeToElement(new { ok = true, points }, InventoryJson));
                return;
            }
            if (InventoryQuery(request, "summary", 1) is { } summary)
            {
                if (summary != "1" || request.QueryString["profile"] != null || request.QueryString["record"] != null)
                    throw new InventoryFault(400, "背包档案摘要不能同时指定档案或扫描记录");
                var profiles = await GetInventoryProfilesAsync(account).ConfigureAwait(false);
                await WriteJson(ctx, JsonSerializer.SerializeToElement(new { ok = true, user = account, profiles }, InventoryJson));
                return;
            }
            var value = await GetInventoryAsync(account, InventoryQuery(request, "profile", 255),
                InventoryQuery(request, "record", 32)).ConfigureAwait(false);
            await WriteJson(ctx, JsonSerializer.SerializeToElement(value, InventoryJson));
        }
        catch (InventoryFault error) { await WriteJson(ctx, new { ok = false, error = error.Message }, error.Status); }
        catch (JsonException) { await WriteJson(ctx, new { ok = false, error = "JSON 格式无效" }, 400); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or SqliteException)
        {
            await WriteJson(ctx, new { ok = false, error = "无法读取或保存背包数据" }, 503);
        }
    }

    internal static (string User, string Profile, string Token, bool Confirmed) ReadInventoryClearRequest(ReadOnlyMemory<byte> bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 4 ||
            !root.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("profile", out var profile) || profile.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("confirmed", out var confirmed) || confirmed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InventoryFault(400, "背包清理字段无效");
        return (user.GetString()!, profile.GetString()!, token.GetString()!, confirmed.GetBoolean());
    }

    internal static (string User, string Profile, string Period, bool Confirmed) ReadInventoryRetentionUpdate(ReadOnlyMemory<byte> bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 4 ||
            !root.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("profile", out var profile) || profile.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("period", out var period) || period.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("confirmed", out var confirmed) || confirmed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InventoryFault(400, "背包保留期限字段无效");
        return (user.GetString()!, profile.GetString()!, period.GetString()!, confirmed.GetBoolean());
    }

    private static string? InventoryQuery(HttpListenerRequest request, string key, int maximum, bool required = false)
    {
        string[]? parts = request.QueryString.GetValues(key);
        if (parts == null && !required) return null;
        if (parts is not [var value] || !ValidInventoryToken(value, maximum))
            throw new InventoryFault(400, "背包查询参数无效或缺失");
        return value;
    }

    internal static (string User, string Category, string Name, bool Followed) ReadInventoryFollow(ReadOnlyMemory<byte> bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 4 ||
            !root.TryGetProperty("user", out var user) || user.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("category", out var category) || category.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
            !root.TryGetProperty("followed", out var followed) || followed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InventoryFault(400, "关注请求字段无效");
        return (user.GetString()!, category.GetString()!, name.GetString()!, followed.GetBoolean());
    }

    private static byte[]? LoadInventoryCatalog()
    {
        using var resource = typeof(WebServer).Assembly.GetManifestResourceStream("SoulLink.BgiInventoryCatalog.json");
        if (resource == null) return null;
        using var catalog = JsonDocument.Parse(resource);
        using var categoriesResource = typeof(WebServer).Assembly.GetManifestResourceStream("SoulLink.PickTemplateCategories.json")!;
        using var categories = JsonDocument.Parse(categoriesResource);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            foreach (var property in catalog.RootElement.EnumerateObject()) property.WriteTo(json);
            json.WritePropertyName("pickCategories");
            categories.RootElement.WriteTo(json);
            json.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private static async Task WriteInventoryCatalogAsync(HttpListenerContext ctx)
    {
        var catalog = InventoryCatalog.Value;
        if (catalog == null) throw new InventoryFault(503, "背包图鉴尚不可用");
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = catalog.Length;
        await ctx.Response.OutputStream.WriteAsync(catalog).ConfigureAwait(false);
        ctx.Response.Close();
    }
}
