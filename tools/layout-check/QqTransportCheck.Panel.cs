using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using SoulLink.Plugins.QqBot;

internal sealed class QqGroupPanelFixture(string appId) : HttpMessageHandler
{
    private const string Group = "fixture-group";
    private const string OwnedPanelId = "p_fixture-owned";
    private const string Cursor = "another/page+==";
    private static readonly string[] Commands = ["菜单", "选会话", "当前会话", "截图到本群", "快捷动作", "RDP", "我的ID"];
    private readonly JsonObject _unrelated = new()
    {
        ["remark"] = "other developer",
        ["items"] = new JsonArray(Link("保留入口"))
    };
    private JsonObject? _owned;
    private string[] _targets = [];
    private int _created;
    private int _updated;
    private int _version;
    private bool _loseCreateReply = true;
    private bool _rejectUpdate;
    private bool _badPage;

    internal static async Task CheckAsync(string appId, string secret)
    {
        using var fixture = new QqGroupPanelFixture(appId);
        using var http = new HttpClient(fixture, disposeHandler: false);
        var transport = new QqTransport(appId, secret, 0, (_, _, _, _) => Task.CompletedTask, _ => { }, http);
        transport.Start();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ct = timeout.Token;
            await Reject<InvalidDataException>(() => transport.SyncGroupPanelAsync(Group, ct), "未返回指令面板编号");
            Require(fixture._created == 1 && fixture._targets.SequenceEqual([Group])
                && fixture._owned!["items"]!.AsArray().Select(item => item!["name"]!.GetValue<string>()).SequenceEqual(Commands),
                "Create one panel for exactly the currently selected group with supported commands.");
            Require(!await transport.SyncGroupPanelAsync(Group, ct) && fixture._created == 1 && fixture._updated == 0,
                "Find the owned panel on a later page after an unconfirmed POST and avoid duplicates.");

            var items = fixture._owned!["items"]!.AsArray();
            var personal = Link("群规");
            var legacy = items.Single(item => item!["name"]!.GetValue<string>() == "我的ID")!;
            items.Remove(legacy);
            legacy["desc"] = "查看机器人用户标识";
            items.Insert(0, legacy);
            items.RemoveAt(2);
            items.Add(personal.DeepClone());
            fixture._rejectUpdate = true;
            await Reject<HttpRequestException>(() => transport.SyncGroupPanelAsync(Group, ct));
            fixture._rejectUpdate = false;
            Require(await transport.SyncGroupPanelAsync(Group, ct) && fixture._updated == 2 && fixture._created == 1
                && fixture._owned!["items"]!.AsArray().Select(item => item!["name"]!.GetValue<string>()).SequenceEqual([..Commands, "群规"])
                && fixture._owned!["items"]!.AsArray()[6]!["desc"]!.GetValue<string>() == "查看本人群成员标识"
                && JsonNode.DeepEquals(fixture._owned!["items"]!.AsArray()[7], personal),
                "PUT restores the action order, updates recognized old descriptions and preserves custom entries.");

            fixture._targets = [Group, "another-group"];
            await Reject<InvalidOperationException>(() => transport.SyncGroupPanelAsync(Group, ct), "关联范围已变更");
            fixture._targets = [Group];
            fixture._badPage = true;
            await Reject<InvalidDataException>(() => transport.SyncGroupPanelAsync(Group, ct), "分页信息无效");
            fixture._badPage = false;

            var conflicting = fixture._owned!["items"]!.AsArray();
            conflicting[5] = Link("RDP");
            await Reject<InvalidOperationException>(() => transport.SyncGroupPanelAsync(Group, ct), "同名");
            await Reject<InvalidOperationException>(() => transport.SyncGroupPanelAsync(Group, ct, () => false));
            Require(fixture._created == 1 && fixture._updated == 2 && fixture._unrelated["items"]!.AsArray().Count == 1,
                "Unknown pagination, conflicts, broader group scope or missing authorization leave remote panels alone.");

            conflicting.RemoveAt(5);
            conflicting.Add(personal.DeepClone());
            Task<bool> Sync(QqShortcutScope scope) => transport.SyncGroupPanelAsync(Group, ct, scope: scope);
            JsonArray CurrentItems() => fixture._owned!["items"]!.AsArray();
            string[] CurrentCommands() => CurrentItems().Where(item => item!["type"]!.GetValue<string>() == "command")
                .Select(item => item!["name"]!.GetValue<string>()).ToArray();
            Require(await Sync(QqShortcutScope.Session) && CurrentCommands().SequenceEqual(["菜单", "当前会话", "截图到本群", "快捷动作", "RDP", "我的ID"]) &&
                CurrentItems().Any(item => JsonNode.DeepEquals(item, personal)) && !await Sync(QqShortcutScope.Session),
                "The owned group panel migrates from global to scope-local commands and preserves its custom link.");
            Require(await Sync(QqShortcutScope.PrimarySession) && CurrentCommands().SequenceEqual(["菜单", "当前会话", "截图到本群", "快捷动作", "我的ID"]) &&
                await Sync(QqShortcutScope.Global) && CurrentCommands().SequenceEqual(Commands) &&
                CurrentItems().Any(item => JsonNode.DeepEquals(item, personal)) && fixture._created == 1 && fixture._targets.SequenceEqual([Group]),
                "Primary and global layouts can reuse the specific-group panel without altering its identity, targets, or custom entries.");
            Console.WriteLine("QQ group panel sync passed group-scoped create, scope migration, pagination, idempotent retry, merge, and association safety.");
        }
        finally { await transport.StopAsync(); }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is not { Scheme: "https", Host: "api.bot.qq.com" } uri)
            throw new InvalidOperationException("Unexpected HTTP host.");
        if (uri.AbsolutePath == "/app/getAppAccessToken" && request.Method == HttpMethod.Post)
            return Reply(new { access_token = "fixture-group-panel", expires_in = 3600 });
        Require(request.Headers.Authorization?.Scheme == "QQBot" &&
            request.Headers.GetValues("X-Union-Appid").Single() == appId, "Panel uses app-scoped OAuth.");

        if (uri.AbsolutePath == "/v2/panels" && request.Method == HttpMethod.Get)
        {
            Require(uri.Query.Contains("scope=group", StringComparison.Ordinal), "List only group panels.");
            if (_badPage) return Reply(new { records = Array.Empty<object>(), next_cursor = "", is_end = false });
            if (!uri.Query.Contains("&cursor=", StringComparison.Ordinal))
                return Reply(new { records = new[] { Record("p_unrelated", _unrelated, "all") }, next_cursor = Cursor, is_end = false });
            Require(uri.Query.EndsWith("&cursor=" + Uri.EscapeDataString(Cursor), StringComparison.Ordinal), "Encode opaque pagination cursors.");
            return _owned == null ? Reply(new { is_end = true }) :
                Reply(new { records = new[] { Record(OwnedPanelId, _owned, "specific") }, next_cursor = "", is_end = true });
        }
        if (uri.AbsolutePath == "/v2/panels" && request.Method == HttpMethod.Post)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            Require(body["scope"]!.GetValue<string>() == "group" && body["target_type"]!.GetValue<string>() == "specific",
                "Create a specific group panel.");
            _created++;
            _owned = body["panel"]!.DeepClone().AsObject();
            _targets = body["group_openids"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
            _version++;
            return _loseCreateReply ? Reply(new { code = 0 }) : Reply(new { panel_id = OwnedPanelId });
        }
        Require(uri.AbsolutePath == "/v2/panels/" + OwnedPanelId, "Never mutate any other panel or group associations.");
        if (request.Method == HttpMethod.Get)
            return Reply(new { panel_id = OwnedPanelId, scope = "group", target_type = "specific", panel = _owned, version = _version, group_openids = _targets });
        Require(request.Method == HttpMethod.Put, "An existing group panel uses PUT.");
        _updated++;
        if (_rejectUpdate) return Reply(new { code = 40030020 }, HttpStatusCode.BadRequest);
        var input = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
        Require(input.Count == 1 && input.ContainsKey("panel"), "Updating content leaves group targets untouched.");
        _owned = input["panel"]!.DeepClone().AsObject();
        return Reply(new { version = ++_version });
    }

    private static object Record(string id, JsonObject panel, string targetType)
        => new { panel_id = id, scope = "group", target_type = targetType, panel };

    private static JsonObject Link(string name) => new() { ["name"] = name, ["type"] = "link", ["link"] = "https://example.test/" };

    private static HttpResponseMessage Reply(object payload, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = JsonContent.Create(payload) };

    private static async Task Reject<T>(Func<Task> action, string? message = null) where T : Exception
    {
        try { await action(); }
        catch (T ex) when (message == null || ex.Message.Contains(message, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected panel rejection.");
    }

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
