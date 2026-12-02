using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static async Task HandleMobileUpdatesAsync(HttpListenerContext context, string path, string method)
    {
        if (!IsAuthorized(context))
        {
            await WriteJson(context, UpdateError("未登录"), 401).ConfigureAwait(false);
            return;
        }

        var request = context.Request;
        var dispatcher = Application.Current.Dispatcher;
        object response;
        if (method == "GET" && path == "/api/updates"
            && TryUpdateQuery(request, out var kind, "kind") && kind is "bgi" or "routes"
            && TryUpdateQuery(request, out var source, "source", optional: true)
            && source is null or "local" or "githubReleases" or "githubActions" or "cnb" or "coordinator" or "manual")
        {
            response = await dispatcher.InvokeAsync(() => MobileUpdateService.CatalogAsync(kind!, source))
                .Task.Unwrap().ConfigureAwait(false);
        }
        else if (method == "GET" && path == "/api/updates/status"
            && TryUpdateQuery(request, out var accountId, "accountId")
            && TryUpdateQuery(request, out var jobId, "jobId"))
        {
            response = await dispatcher.InvokeAsync(() => MobileUpdateService.Status(accountId!, jobId!))
                .Task.ConfigureAwait(false);
        }
        else if (method == "GET" && path == "/api/updates/settings"
            && TryUpdateQuery(request, out var settingsKind, "kind") && settingsKind is "bgi" or "routes"
            && TryUpdateQuery(request, out var settingsAccount, "accountId"))
        {
            response = await dispatcher.InvokeAsync(() => MobileUpdateService.GetSettingsAsync(settingsKind!, settingsAccount!))
                .Task.Unwrap().ConfigureAwait(false);
        }
        else if (method == "POST" && request.QueryString.Count == 0)
        {
            var fields = await ReadMobileUpdateFieldsAsync(request).ConfigureAwait(false);
            response = fields == null ? UpdateError("更新请求格式无效")
                : await dispatcher.InvokeAsync(() => ApplyMobileUpdateRequest(path, fields)).Task.ConfigureAwait(false);
        }
        else
        {
            response = UpdateError("更新请求参数无效");
        }

        await WriteJson(context, response).ConfigureAwait(false);
    }

    private static object UpdateError(string message) => new { ok = false, error = message };

    private static bool TryUpdateQuery(HttpListenerRequest request, out string? value, string key, bool optional = false)
    {
        value = null;
        var values = request.QueryString.GetValues(key);
        if (values == null) return optional;
        if (values.Length != 1 || values[0] is not { Length: > 0 and <= 128 } text || text.Trim() != text)
            return false;
        value = text;
        return true;
    }

    private static object ApplyMobileUpdateRequest(string path, Dictionary<string, JsonElement> fields)
    {
        string? accountId = UpdateFieldText(fields, "accountId");
        if (accountId == null) return UpdateError("更新请求缺少账号");
        string? kind = UpdateFieldText(fields, "kind");
        if (path == "/api/updates/run" && kind is "bgi" or "routes" && fields.Count is 2 or 3
            && (fields.Count == 2 || fields.ContainsKey("packageId")))
        {
            string? packageId = UpdateFieldText(fields, "packageId");
            if ((kind == "bgi" && packageId != null)
                || (kind == "routes" && (!fields.TryGetValue("packageId", out var package) || package.ValueKind == JsonValueKind.Null)))
                return MobileUpdateService.Start(kind, accountId, packageId);
        }
        else if (path == "/api/updates/settings" && kind is "bgi" or "routes" && fields.Count == 4
            && UpdateFieldText(fields, "revision") is { } revision && fields.TryGetValue("settings", out var values)
            && values.ValueKind == JsonValueKind.Object)
        {
            return MobileUpdateService.SaveSettings(kind, accountId, revision, values);
        }
        else if (path == "/api/updates/cancel" && fields.Count == 2 && UpdateFieldText(fields, "jobId") is { } jobId)
        {
            return MobileUpdateService.Cancel(accountId, jobId);
        }

        return UpdateError("更新请求参数无效");
    }

    private static string? UpdateFieldText(Dictionary<string, JsonElement> fields, string name)
        => fields.TryGetValue(name, out var field) && field.ValueKind == JsonValueKind.String
            && field.GetString() is { Length: > 0 and <= 128 } value && value.Trim() == value ? value : null;

    private static async Task<Dictionary<string, JsonElement>?> ReadMobileUpdateFieldsAsync(HttpListenerRequest request)
    {
        if (request.ContentLength64 is <= 0 or > 4096
            || !string.Equals(request.ContentType?.Split(';', 2)[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            using var document = await JsonDocument.ParseAsync(request.InputStream).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in document.RootElement.EnumerateObject())
            {
                if (field.Name is not ("kind" or "accountId" or "packageId" or "revision" or "settings" or "jobId")
                    || !fields.TryAdd(field.Name, field.Value.Clone())) return null;
            }
            return fields;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
