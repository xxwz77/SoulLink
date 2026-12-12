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
        "ok", "snapshotComplete", "deviceId", "lanAddress", "version", "themeDark", "recordFps", "recordQuality", "recordKeepSeconds",
        "streamFps", "videoBitrate", "nvencPreset", "vbvBufferIncreasePercent", "captureMode"
    ];

    private static readonly string[] RemoteSessionFields =
    [
        "id", "user", "nick", "label", "sessionId", "bound", "online", "rdpState", "rdpFps", "rdpReducedFps",
        "bgiRunning", "currentRunId",
        "runtimeComplete", "bgiLogIdleMinutes", "today", "recording", "screen", "taskName", "configGroup",
        "taskElapsed", "routeProgress", "round", "role", "eta", "roundRemain", "action", "actionAt", "actionOutcome",
        "activeCharacter", "activeCharacterAt", "recentSkill", "recentSkillOutcome", "recentSkillAt",
        "recentAttack", "recentAttackAt", "recentFood", "recentFoodOutcome", "recentFoodAt", "errorCount",
        "pickTotal", "currentPicks", "primarySession", "lanPaired"
    ];

    internal static async Task<JsonObject> RemoteOverviewAsync(bool includePicks, bool canLive, bool canControl)
    {
        var source = JsonSerializer.SerializeToNode(await ApiSessionsAsync(includePicks).ConfigureAwait(false))!.AsObject();
        return ProjectRemoteOverview(source, canLive, canControl);
    }

    private static JsonObject ProjectRemoteOverview(JsonObject source, bool canLive, bool canControl)
    {
        var result = PickRemoteFields(source, RemoteRootFields);
        result["modules"] = ProjectRemoteModules(source["modules"] as JsonObject);
        var sessions = new JsonArray();
        if (source["sessions"] is JsonArray rows)
        {
            foreach (var row in rows.OfType<JsonObject>())
            {
                var session = PickRemoteFields(row, RemoteSessionFields);
                var sessionId = row["sessionId"]?.GetValue<int>() ?? 0;
                bool primary = row["primarySession"]?.GetValue<bool>() == true;
                var target = canLive ? FindRemoteAgent(sessionId) : null;
                bool videoEnabled = target is { } agent && string.Equals(agent.AccountId,
                    row["id"]?.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
                bool canWrite = canControl && row["remoteControlEnabled"]?.GetValue<bool>() == true;
                session["videoEnabled"] = videoEnabled;
                session["remoteControlEnabled"] = videoEnabled && canWrite;
                session["remoteFeatureWrites"] = canWrite && !primary;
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

    internal static object RemoteStatus() => new { ok = true, modules = CurrentMobileModules() };

    internal static bool BgiTaskEditEnabled => DesktopPlugins.IsModuleRunning(DesktopPlugins.BgiTaskEditId);

    private static object CurrentMobileModules() => new
    {
        bgiTaskEdit = BgiTaskEditEnabled,
        miyoushe = MiyousheModules.IsEnabled("cn"),
        hoyolab = MiyousheModules.IsEnabled("os"),
        primarySessionRemote = DesktopPlugins.IsModuleRunning(DesktopPlugins.PrimarySessionRemoteId)
    };

    private static JsonObject ProjectRemoteModules(JsonObject? modules)
    {
        bool Enabled(string name) => modules?[name] is JsonValue value &&
            value.TryGetValue<bool>(out bool enabled) && enabled;
        return new JsonObject
        {
            ["bgiTaskEdit"] = Enabled("bgiTaskEdit"),
            ["miyoushe"] = Enabled("miyoushe"),
            ["hoyolab"] = Enabled("hoyolab"),
            ["primarySessionRemote"] = Enabled("primarySessionRemote")
        };
    }

    private static JsonObject PickRemoteFields(JsonObject source, IEnumerable<string> fields)
    {
        var result = new JsonObject();
        foreach (string key in fields)
            if (source.TryGetPropertyValue(key, out var value)) result[key] = value?.DeepClone();
        return result;
    }

    internal static bool CheckRemoteFeatureTarget(RemoteFeatureRoute route, IReadOnlyDictionary<string, string> query,
        JsonElement body, out string error)
    {
        if (route.Kind == RemoteFeatureKind.MainWrite && route.Path.StartsWith("/api/miyoushe/", StringComparison.Ordinal)
            && body.ValueKind == JsonValueKind.Object)
        {
            var regions = body.EnumerateObject().Where(field => field.Name.Equals("region", StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            if (regions.Length > 1 || regions.Length == 1 && (regions[0].Value.ValueKind != JsonValueKind.String ||
                !RemoteFeatureRoutes.IsOfficialDataRegion(regions[0].Value.GetString())))
            {
                error = "区服须为 cn 或 os。";
                return false;
            }
        }
        error = "请求没有指定有效的本机账号。";
        if (route.Path is "/api/bgi/runs" or "/api/bgi/runs/routes" or "/api/bgi/runs/detail" or "/api/bgi/runs/log")
        {
            query.TryGetValue("profile", out string? profile);
            if (!query.TryGetValue("user", out string? runUser))
                return route.Path == "/api/bgi/runs/detail" && profile == null &&
                    query.TryGetValue("id", out string? runId) && !string.IsNullOrWhiteSpace(runId);
            return !string.IsNullOrWhiteSpace(runUser) && runUser == runUser.Trim() &&
                FindBgiDataAccount(runUser, profile) != null;
        }
        List<Account> accounts = AccountScope.Accounts(App.Config);
        bool byId = false;
        string? identity;
        if (route.Kind is RemoteFeatureKind.TaskRead or RemoteFeatureKind.TaskWrite ||
            route.Path is "/api/bgi/editor/status" or "/api/miyoushe/history")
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
            else if (route.Path.StartsWith("/api/miyoushe/", StringComparison.Ordinal))
                key = "";
            else
            {
                if (body.EnumerateObject().Any(field => field.Name.Equals("account", StringComparison.OrdinalIgnoreCase)))
                    return false;
                key = "user";
            }
            identity = key.Length == 0 ? ReadRemoteMiyousheTarget(body) : ReadRemoteTarget(body, key);
        }
        else if (route.Path.StartsWith("/api/miyoushe/", StringComparison.Ordinal) ||
            (route.Path.StartsWith("/api/bgi/", StringComparison.Ordinal) &&
                route.Path is not ("/api/bgi/runs/detail" or "/api/bgi/inventory/catalog")))
            query.TryGetValue("user", out identity);
        else
            return true;

        if (string.IsNullOrWhiteSpace(identity) || identity != identity.Trim()) return false;
        if (route.Kind == RemoteFeatureKind.MainWrite && route.Path.StartsWith("/api/workbench/", StringComparison.Ordinal) &&
            ReadRemoteTarget(body, "kind") == "action")
        {
            error = "该账号未开启远控权限。";
            return WorkbenchCanControlActionTarget(App.Config, identity, true);
        }
        var matches = accounts.Where(account => string.Equals(byId ? account.Id : account.UserName, identity,
            byId ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length != 1) return false;
        error = "该账号未开启远控权限。";
        if (route.RequiresControl && !WorkbenchCanControl(App.Config, matches[0].Id)) return false;
        if (route.Path != "/api/workbench/save") return true;
        var batch = body.EnumerateObject().Where(field => field.Name.Equals("planAccounts", StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (batch.Length == 0) return true;
        return batch.Length == 1 && batch[0].Value.ValueKind == JsonValueKind.Array
            && batch[0].Value.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String
                && WorkbenchCanControl(App.Config, item.GetString()));
    }

    private static string? ReadRemoteMiyousheTarget(JsonElement body)
    {
        var fields = body.EnumerateObject().Where(field => field.Name.Equals("account", StringComparison.OrdinalIgnoreCase) ||
            field.Name.Equals("user", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return fields.Length == 1 && fields[0].Value.ValueKind == JsonValueKind.String ? fields[0].Value.GetString() : null;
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
        if ((route.Path is "/api/bgi/inventory" or "/api/updates" or "/api/updates/settings") && !cloudCanControl ||
            route.Path is "/taskedit/api/picklists" or "/taskedit/api/templatelists" ||
            route.Kind == RemoteFeatureKind.TaskWrite)
        {
            var json = JsonNode.Parse(bytes) as JsonObject ?? throw new JsonException();
            if (route.Path == "/api/updates" && json["targets"] is JsonArray targets)
                foreach (var item in targets.OfType<JsonObject>()) item["canControl"] = false;
            if (route.Path == "/api/updates/settings" && json["settings"] is JsonObject settings)
            {
                settings["canEditOptions"] = false;
                settings["canEditTarget"] = false;
                settings["canEditManualSource"] = false;
                settings.Remove("manualSourceUrl");
            }
            if (route.Path == "/api/bgi/inventory")
            {
                json["canChangeRetention"] = false;
                json.Remove("clearToken");
            }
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
        if (PrimarySessionRemote.GetTarget() is { } primary && primary.SessionId == sessionId)
            return new RemoteAgent(primary.AccountId, primary.Pid, primary.Port, primary.Token);
        if (sessionId <= 0 || RelayClient.FindBySession(sessionId) is not { AgentPid: > 0 } relay) return null;
        var config = App.Config;
        var account = AccountScope.Accounts(config).FirstOrDefault(item =>
            string.Equals(item.Id, relay.AccountId, StringComparison.OrdinalIgnoreCase));
        if (account == null || AccountScope.IsPrimaryUser(account) || string.IsNullOrWhiteSpace(account.UserName) || !BgiPathResolver.IsPinned(account.UserName) ||
            AccountStateCenter.Get(account.Id)?.SessionId != sessionId)
            return null;

        int port = ResolveDirectPort(account.Id);
        string token = config.Settings.WebPassword ?? "";
        if (port == 0 || (token.Length == 0 && !config.Settings.WebAllowNoToken)) return null;
        return new RemoteAgent(account.Id, relay.AgentPid, port, token);
    }
}
