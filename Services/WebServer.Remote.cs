using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using SoulLink.Models;
using SoulLink.RemoteProtocol;

namespace SoulLink.Services;

public static partial class WebServer
{
    internal readonly record struct RemoteAgent(string AccountId, int Pid, int Port, string Token);

    private static readonly string[] RemoteRootFields =
    [
        "ok", "snapshotComplete", "version", "themeDark", "recordFps", "recordQuality", "recordKeepSeconds",
        "streamFps", "videoBitrate", "nvencPreset", "vbvBufferIncreasePercent", "captureMode"
    ];

    private static readonly string[] RemoteSessionFields =
    [
        "id", "user", "nick", "label", "sessionId", "bound", "online", "bgiRunning", "currentRunId",
        "runtimeComplete", "bgiLogIdleMinutes", "today", "recording", "screen", "taskName", "configGroup",
        "routeProgress", "round", "role", "eta", "roundRemain", "action", "actionAt", "actionOutcome",
        "activeCharacter", "activeCharacterAt", "recentSkill", "recentSkillOutcome", "recentSkillAt",
        "recentAttack", "recentAttackAt", "recentFood", "recentFoodOutcome", "recentFoodAt", "errorCount",
        "pickTotal", "currentPicks"
    ];

    internal static async Task<JsonObject> RemoteOverviewAsync(bool includePicks, bool canLive, bool canControl)
    {
        var source = JsonSerializer.SerializeToNode(await ApiSessionsAsync(includePicks).ConfigureAwait(false))!.AsObject();
        return ProjectRemoteOverview(source, canLive, canControl);
    }

    private static JsonObject ProjectRemoteOverview(JsonObject source, bool canLive, bool canControl)
    {
        var result = PickRemoteFields(source, RemoteRootFields);
        var sessions = new JsonArray();
        if (source["sessions"] is JsonArray rows)
        {
            foreach (var row in rows.OfType<JsonObject>())
            {
                var session = PickRemoteFields(row, RemoteSessionFields);
                var sessionId = row["sessionId"]?.GetValue<int>() ?? 0;
                bool videoEnabled = canLive && FindRemoteAgent(sessionId) != null;
                bool canWrite = canControl && row["remoteControlEnabled"]?.GetValue<bool>() == true;
                session["videoEnabled"] = videoEnabled;
                session["remoteControlEnabled"] = videoEnabled && canWrite;
                session["remoteFeatureWrites"] = canWrite;
                string route = row["routeFile"]?.GetValue<string>() ?? "";
                session["routeFile"] = route.Split('/', '\\').Last();
                sessions.Add(session);
            }
        }
        result["sessions"] = sessions;
        result["remoteFeatures"] = true;
        result["remoteFeatureWrites"] = canControl;
        result["remoteControlEnabled"] = sessions.OfType<JsonObject>().Any(row => row["remoteControlEnabled"]?.GetValue<bool>() == true);
        return result;
    }

    private static JsonObject PickRemoteFields(JsonObject source, IEnumerable<string> fields)
    {
        var result = new JsonObject();
        foreach (string key in fields)
            if (source.TryGetPropertyValue(key, out var value)) result[key] = value?.DeepClone();
        return result;
    }

    internal static int RemoteFeaturePort(RemoteFeatureRoute route)
    {
        int mainPort = RunningPort;
        if (mainPort <= 0 || WebHost.InternalPort != mainPort) return 0;
        if (route.Kind is not (RemoteFeatureKind.TaskRead or RemoteFeatureKind.TaskWrite)) return mainPort;
        int editorPort = WebHost.ExternalPort;
        return editorPort == mainPort ? 0 : editorPort;
    }

    internal static bool CheckRemoteFeatureTarget(RemoteFeatureRoute route, IReadOnlyDictionary<string, string> query,
        JsonElement body, out string error)
    {
        error = "请求没有指定有效的本机账号。";
        List<Account> accounts = AccountScope.Accounts(App.Config);
        bool byId = false;
        string? identity;
        if (route.Kind is RemoteFeatureKind.TaskRead or RemoteFeatureKind.TaskWrite || route.Path == "/api/bgi/editor/status")
            query.TryGetValue("account", out identity);
        else if (route.Path is "/api/miyoushe/mora/composition" or "/api/updates/status"
            || (route.Path == "/api/updates/settings" && route.Kind == RemoteFeatureKind.MainRead))
        {
            byId = true;
            query.TryGetValue("accountId", out identity);
        }
        else if (route.Kind == RemoteFeatureKind.MainWrite)
        {
            if (body.ValueKind != JsonValueKind.Object) return false;
            string key;
            if (route.Path.StartsWith("/api/workbench/", StringComparison.Ordinal)
                || route.Path is "/api/updates/run" or "/api/updates/settings" or "/api/updates/cancel")
            {
                key = "accountId";
                byId = true;
            }
            else if (route.Path.StartsWith("/api/bgi/editor/", StringComparison.Ordinal))
                key = "account";
            else
            {
                // The local Miyoushe handler gives the 'account' alias precedence over 'user'.
                if (body.EnumerateObject().Any(field => field.Name.Equals("account", StringComparison.OrdinalIgnoreCase)))
                    return false;
                key = "user";
            }
            identity = ReadRemoteTarget(body, key);
        }
        else if (route.Path.StartsWith("/api/miyoushe/", StringComparison.Ordinal) ||
            (route.Path.StartsWith("/api/bgi/", StringComparison.Ordinal) &&
                route.Path is not ("/api/bgi/runs/detail" or "/api/bgi/inventory/catalog")))
            query.TryGetValue("user", out identity);
        else
            return true;

        if (string.IsNullOrWhiteSpace(identity) || identity != identity.Trim()) return false;
        var matches = accounts.Where(account => string.Equals(byId ? account.Id : account.UserName, identity,
            byId ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) return false;
        error = "该账号未开启远控权限。";
        if (route.RequiresControl && !App.Config.Settings.IsRemoteControlEnabledFor(matches[0].Id)) return false;
        if (route.Path != "/api/workbench/save") return true;
        var batch = body.EnumerateObject().Where(field => field.Name.Equals("planAccounts", StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (batch.Length == 0) return true;
        return batch.Length == 1 && batch[0].Value.ValueKind == JsonValueKind.Array
            && batch[0].Value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String
                && accounts.Any(account => account.Id == item.GetString() && App.Config.Settings.IsRemoteControlEnabledFor(account.Id)));
    }

    private static string? ReadRemoteTarget(JsonElement body, string key)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        var fields = body.EnumerateObject().Where(field => field.Name.Equals(key, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return fields.Length == 1 && fields[0].Value.ValueKind == JsonValueKind.String ? fields[0].Value.GetString() : null;
    }

    internal static byte[] RemoteFeatureJson(RemoteFeatureRoute route, bool cloudCanControl, byte[] bytes)
    {
        if (route.Path == "/taskedit/api/version")
        {
            var json = JsonNode.Parse(bytes) as JsonObject ?? throw new JsonException();
            if (json.Remove("root")) json["configured"] = true;
            return JsonSerializer.SerializeToUtf8Bytes(json);
        }
        if ((route.Path is "/api/workbench" or "/api/workbench/item" or "/api/bgi/inventory" or "/api/updates" or "/api/updates/settings") && !cloudCanControl ||
            route.Path is "/taskedit/api/picklists" or "/taskedit/api/templatelists" ||
            route.Kind == RemoteFeatureKind.TaskWrite)
        {
            var json = JsonNode.Parse(bytes) as JsonObject ?? throw new JsonException();
            if (route.Path == "/api/workbench" && json["accounts"] is JsonArray accounts)
                foreach (var item in accounts.OfType<JsonObject>()) item["canControl"] = false;
            if (route.Path == "/api/workbench/item") json.Remove("planAccounts");
            if (route.Path == "/api/updates" && json["targets"] is JsonArray targets)
                foreach (var item in targets.OfType<JsonObject>()) item["canControl"] = false;
            if (route.Path == "/api/updates/settings" && json["settings"] is JsonObject settings)
            {
                settings["canEditOptions"] = false;
                settings["canEditTarget"] = false;
            }
            if (route.Path == "/api/bgi/inventory") json["canChangeRetention"] = false;
            if (route.Kind is RemoteFeatureKind.TaskRead or RemoteFeatureKind.TaskWrite)
            {
                json.Remove("root");
                json.Remove("backup");
            }
            return JsonSerializer.SerializeToUtf8Bytes(json);
        }
        return bytes;
    }

    internal static RemoteAgent? FindRemoteAgent(int sessionId)
    {
        if (sessionId <= 0 || RelayClient.FindBySession(sessionId) is not { AgentPid: > 0 } relay) return null;
        var config = App.Config;
        var account = AccountScope.Accounts(config).FirstOrDefault(item =>
            string.Equals(item.Id, relay.AccountId, StringComparison.OrdinalIgnoreCase));
        if (account == null || string.IsNullOrWhiteSpace(account.UserName) || !BgiPathResolver.IsPinned(account.UserName) ||
            AccountStateCenter.Get(account.Id)?.SessionId != sessionId)
            return null;

        int port = ResolveDirectPort(account.Id);
        string token = config.Settings.WebPassword ?? "";
        if (port == 0 || (token.Length == 0 && !config.Settings.WebAllowNoToken)) return null;
        return new RemoteAgent(account.Id, relay.AgentPid, port, token);
    }
}
