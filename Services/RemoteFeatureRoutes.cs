using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SoulLink.RemoteProtocol;

internal enum RemoteFeatureKind
{
    Status, Sessions, Stream, StreamInput, StreamIdr, StreamDiagnostics, MainRead, MainWrite, TaskRead, TaskWrite
}

internal readonly record struct RemoteFeatureRoute(string Path, RemoteFeatureKind Kind, string[] QueryKeys)
{
    internal bool IsStream => Kind == RemoteFeatureKind.Stream;
    internal bool RequiresVip => Kind is RemoteFeatureKind.Stream or RemoteFeatureKind.StreamInput
        or RemoteFeatureKind.StreamIdr or RemoteFeatureKind.StreamDiagnostics;
    internal bool RequiresControl => Kind is RemoteFeatureKind.StreamInput or RemoteFeatureKind.MainWrite
        or RemoteFeatureKind.TaskWrite || Path == "/api/updates/status";
    internal bool NeedsBody => BodyLimit > 0;
    internal int BodyLimit => Kind switch
    {
        RemoteFeatureKind.StreamInput => 64 * 1024,
        RemoteFeatureKind.TaskWrite => 512 * 1024,
        RemoteFeatureKind.MainWrite when Path.StartsWith("/api/workbench/", StringComparison.Ordinal) ||
            Path == "/api/session-trust/workbench/save" => 512 * 1024,
        RemoteFeatureKind.MainWrite when Path.StartsWith("/api/bgi/", StringComparison.Ordinal) => 4 * 1024,
        RemoteFeatureKind.MainWrite => 8 * 1024,
        _ => 0
    };
}

internal static class RemoteFeatureRoutes
{
    private static readonly string[] TaskAccount = ["account"];
    private static readonly string[] TaskPickLists = ["account", "group"];
    private static readonly Dictionary<(string Method, string Path), RemoteFeatureRoute> Fixed = CreateRoutes();

    private static Dictionary<(string, string), RemoteFeatureRoute> CreateRoutes()
    {
        var routes = new Dictionary<(string, string), RemoteFeatureRoute>();
        void Get(string path, RemoteFeatureKind kind, params string[] keys) => routes.Add(("GET", path), new(path, kind, keys));
        void Post(string path, RemoteFeatureKind kind, params string[] keys) => routes.Add(("POST", path), new(path, kind, keys));
        void Read(string path, params string[] keys) => Get(path, RemoteFeatureKind.MainRead, keys);
        void Write(string path) => Post(path, RemoteFeatureKind.MainWrite);

        Get("/api/status", RemoteFeatureKind.Status);
        Get("/api/sessions", RemoteFeatureKind.Sessions, "picks");
        Get("/stream", RemoteFeatureKind.Stream, "sessionId", "v");
        Post("/stream/input", RemoteFeatureKind.StreamInput, "sessionId");
        Post("/stream/idr", RemoteFeatureKind.StreamIdr, "sessionId");
        Get("/api/live/diagnostics", RemoteFeatureKind.StreamDiagnostics, "sessionId");

        Read("/api/bgi/runs", "user", "profile", "days", "date", "native");
        Read("/api/bgi/runs/routes", "user", "profile", "days", "date");
        Read("/api/bgi/runs/detail", "id", "user", "profile", "days", "latest");
        Read("/api/bgi/runs/log", "user", "profile", "runId", "day", "srcFile", "routeId", "offset", "limit", "after");
        Read("/api/bgi/picks", "user", "days", "date", "kind", "offset", "limit", "summary");
        Read("/api/bgi/stats", "user");
        Read("/api/bgi/inventory", "user", "profile", "record", "summary");
        Read("/api/bgi/inventory/catalog");
        Read("/api/bgi/inventory/history", "user", "profile", "category", "name");
        Write("/api/bgi/inventory/follow");
        Write("/api/bgi/inventory/retention");
        Write("/api/bgi/inventory/clear");
        Read("/api/bgi/editor/status", "account");
        Write("/api/bgi/editor/start");
        Write("/api/bgi/editor/stop");

        Read("/api/miyoushe/mora/summary", "user", "days", "date", "calendar", "region");
        Read("/api/miyoushe/mora/composition", "accountId", "region");
        Read("/api/miyoushe/roles", "user", "region");
        Read("/api/miyoushe/sign/settings", "user", "region");
        Read("/api/miyoushe/sign/logs", "user", "region", "limit", "batchId");
        Read("/api/miyoushe/sign/calendar", "user", "region", "uid");
        Read("/api/miyoushe/login/status", "user", "region");
        Write("/api/miyoushe/sign/run");
        Read("/api/miyoushe/diary-income", "user", "region", "gameUid");
        Read("/api/miyoushe/history", "account", "region", "uid");
        Write("/api/miyoushe/roles");
        Write("/api/miyoushe/sign/settings");

        Read("/api/workbench");
        Read("/api/workbench/item", "kind", "id");
        Read("/api/workbench/copy", "kind", "id");
        Read("/api/workbench/run", "id");
        Read("/api/session-trust/workbench");
        Read("/api/session-trust/workbench/item", "kind", "id");
        Write("/api/session-trust/workbench/save");
        Write("/api/workbench/save");
        Write("/api/workbench/run");
        Write("/api/workbench/delete");
        Write("/api/workbench/copy");

        Read("/api/updates", "kind", "source");
        Read("/api/messages/feed", "after", "user");
        Read("/api/updates/android-experimental");
        Read("/api/updates/status", "accountId", "jobId");
        Read("/api/updates/settings", "kind", "accountId");
        Write("/api/updates/run");
        Write("/api/updates/settings");
        Write("/api/updates/cancel");

        foreach (string name in new[] { "version", "capabilities", "groups", "onedragons",
            "pickable/pathing", "pickable/keymouse", "pickable/solotasks" })
            Get("/taskedit/api/" + name, RemoteFeatureKind.TaskRead, TaskAccount);
        Get("/taskedit/api/pickable/js", RemoteFeatureKind.TaskRead, "account", "details");
        Get("/taskedit/api/jssettings", RemoteFeatureKind.TaskRead, "account", "folder");
        Post("/taskedit/api/onedragons", RemoteFeatureKind.TaskWrite, TaskAccount);
        foreach (string name in new[] { "picklists", "templatelists" })
        {
            Get("/taskedit/api/" + name, RemoteFeatureKind.TaskRead, TaskPickLists);
            Post("/taskedit/api/" + name, RemoteFeatureKind.TaskWrite, TaskPickLists);
        }
        return routes;
    }

    internal static bool TryMatch(string method, string rawPath, out RemoteFeatureRoute route)
    {
        route = default;
        if (rawPath.Length is < 1 or > 2048 || rawPath[0] != '/') return false;
        if (Fixed.TryGetValue((method, rawPath), out route)) return true;
        if (method is not ("GET" or "POST") || !rawPath.StartsWith("/taskedit/api/", StringComparison.Ordinal))
            return false;

        string[] parts = rawPath["/taskedit/api/".Length..].Split('/');
        if (parts.Length is < 2 or > 3 || parts[0] is not ("groups" or "onedragons") ||
            !TryName(parts[1], out string name))
            return false;
        if (parts.Length == 3 && (method != "POST" || parts[0] != "onedragons" || parts[2] is not ("rename" or "delete")))
            return false;

        string suffix = parts.Length == 3 ? "/" + parts[2] : "";
        route = new("/taskedit/api/" + parts[0] + "/" + name + suffix,
            method == "GET" ? RemoteFeatureKind.TaskRead : RemoteFeatureKind.TaskWrite, TaskAccount);
        return true;
    }

    internal static bool TryNormalizeQuery(RemoteFeatureRoute route, string? rawQuery, out string query,
        out Dictionary<string, string> values)
    {
        query = "";
        values = new(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(rawQuery))
        {
            if (rawQuery.Length > 8192 || rawQuery[0] != '?' || rawQuery.Length == 1) return false;
            foreach (string part in rawQuery[1..].Split('&'))
            {
                int separator = part.IndexOf('=');
                if (separator <= 0 || !TryDecode(part[..separator], form: true, out var key) ||
                    Array.IndexOf(route.QueryKeys, key) < 0 ||
                    !TryDecode(part[(separator + 1)..], form: true, out var value) || !values.TryAdd(key, value))
                    return false;
            }
        }

        if (route.RequiresVip)
        {
            if (!values.TryGetValue("sessionId", out string? session) ||
                !int.TryParse(session, NumberStyles.None, CultureInfo.InvariantCulture, out int id) || id <= 0)
                return false;
            if (values.TryGetValue("v", out string? version) && version != "2") return false;
            values["sessionId"] = id.ToString(CultureInfo.InvariantCulture);
            if (route.IsStream) values["v"] = "2";
        }
        if (route.Kind == RemoteFeatureKind.Sessions && values.TryGetValue("picks", out string? picks) && picks != "1")
            return false;
        if (route.Kind is RemoteFeatureKind.TaskRead or RemoteFeatureKind.TaskWrite &&
            (!values.TryGetValue("account", out string? account) || string.IsNullOrWhiteSpace(account)))
            return false;
        if (values.TryGetValue("details", out string? details) && details != "1") return false;
        if (values.TryGetValue("group", out string? group) && !TryName(Uri.EscapeDataString(group), out _)) return false;

        if (values.TryGetValue("region", out string? region) && !IsOfficialDataRegion(region))
            return false;
        if (values.TryGetValue("batchId", out string? batchId))
        {
            if (!Guid.TryParseExact(batchId, "N", out var batch)) return false;
            values["batchId"] = batch.ToString("N");
        }

        var canonical = new StringBuilder();
        foreach (var (key, value) in values)
        {
            canonical.Append(canonical.Length == 0 ? '?' : '&');
            canonical.Append(key).Append('=').Append(Uri.EscapeDataString(value));
        }
        query = canonical.ToString();
        return true;
    }

    internal static bool IsOfficialDataRegion(string? region) => region is "cn" or "os";

    private static bool TryName(string segment, out string encoded)
    {
        encoded = "";
        if (segment.Contains('#') || !TryDecode(segment, form: false, out string name) ||
            name.Length is < 1 or > 220 || name != name.Trim() || name.EndsWith('.') ||
            name.IndexOfAny(['<', '>', ':', '"', '/', '\\', '|', '?', '*']) >= 0 ||
            IsDeviceName(name))
            return false;
        // A decoded escape could be interpreted again by a legacy downstream handler.
        for (int index = 0; index + 2 < name.Length; index++)
            if (name[index] == '%' && Uri.IsHexDigit(name[index + 1]) && Uri.IsHexDigit(name[index + 2])) return false;
        encoded = Uri.EscapeDataString(name);
        return true;
    }

    private static bool IsDeviceName(string name)
    {
        string stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
            stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³';
    }

    private static bool TryDecode(string input, bool form, out string value)
    {
        value = "";
        for (int index = 0; index < input.Length; index++)
        {
            if (input[index] != '%') continue;
            if (index + 2 >= input.Length || !Uri.IsHexDigit(input[index + 1]) || !Uri.IsHexDigit(input[index + 2]))
                return false;
            index += 2;
        }
        value = Uri.UnescapeDataString(form ? input.Replace('+', ' ') : input);
        foreach (char item in value)
            if (char.IsControl(item)) return false;
        return true;
    }
}
