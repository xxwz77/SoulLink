using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using SoulLink.Plugins.QqBot;

internal sealed class QqMenuFixture(string appId) : HttpMessageHandler
{
    private JsonArray? _items;
    private int _version;
    private int _puts;
    private int _gets;
    private int _oauth;
    private bool _unauthorizedGet = true;
    private bool _loseReply;
    private bool _ignorePut;
    private HttpStatusCode? _putError;
    private Action? _onGet;
    private bool _badGet;
    private JsonObject? _overrideGet;

    internal static async Task CheckAsync(string appId, string secret)
    {
        using var fixture = new QqMenuFixture(appId);
        using var http = new HttpClient(fixture, disposeHandler: false);
        var transport = new QqTransport(appId, secret, 0, (_, _, _, _) => Task.CompletedTask, _ => { }, http);
        transport.Start();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var ct = timeout.Token;
            Require(await transport.SyncShortcutMenuAsync(ct) && fixture._puts == 1 && fixture._oauth == 2,
                "First synchronization reads Tencent's empty menu without a version, writes and reads back the buttons.");
            var installed = fixture._items![0]!.AsObject();
            var picker = fixture._items[1]!.AsObject();
            var commands = installed["sub_menu_items"]!.AsArray().Select(item => item!["send_message"]!.GetValue<string>());
            var expectedPicker = JsonNode.Parse("""{"name":"选会话","type":"send_message","send_message":"选择会话"}""");
            var legacyPicker = JsonNode.Parse("""
                {"name":"选会话","type":"menu","sub_menu_items":[
                  {"name":"会话列表","type":"send_message","send_message":"会话列表"},
                  {"name":"选择第1项","type":"send_message","send_message":"选择第1项"},
                  {"name":"选择第2项","type":"send_message","send_message":"选择第2项"},
                  {"name":"下一页","type":"send_message","send_message":"会话下一页"},
                  {"name":"确认选择","type":"send_message","send_message":"确认选择"}
                ]}
                """);
            Require(installed["name"]!.GetValue<string>() == "⚙SoulLink" && installed["type"]!.GetValue<string>() == "menu"
                && commands.SequenceEqual(["截图", "动作列表", "启动RDP", "注销RDP", "重启RDP"])
                && JsonNode.DeepEquals(picker, expectedPicker),
                "The app-wide native picker is a single direct entry and contains no per-account fields.");
            Require(!await transport.SyncShortcutMenuAsync(ct) && fixture._puts == 1, "A second synchronization makes no PUT.");

            var other = (JsonObject)JsonNode.Parse("""{"name":"原菜单","type":"menu","sub_menu_items":[{"name":"官网","type":"link","link":"https://example.test/"}]}""")!;
            var customChild = new JsonObject { ["name"] = "原说明", ["type"] = "link", ["link"] = "https://example.test/help" };
            var partial = installed.DeepClone().AsObject();
            var children = partial["sub_menu_items"]!.AsArray();
            children.RemoveAt(2);
            fixture.Set([other.DeepClone(), partial]);
            Require(await transport.SyncShortcutMenuAsync(ct) && fixture._puts == 2 && JsonNode.DeepEquals(fixture._items![0], other)
                && JsonNode.DeepEquals(fixture._items[1]!["sub_menu_items"]![2], children[2]),
                "Unrelated menus, submenus and their order are preserved.");

            fixture.Set([new JsonObject { ["name"] = "soullink", ["type"] = "link", ["link"] = "https://example.test/" }]);
            await Reject<InvalidOperationException>(() => transport.SyncShortcutMenuAsync(ct), "同名");
            fixture.Set(new JsonArray(Enumerable.Range(0, 10).Select(i => Existing(i)).ToArray()));
            await Reject<InvalidOperationException>(() => transport.SyncShortcutMenuAsync(ct), "10 项");
            var overfull = partial.DeepClone().AsObject();
            overfull["sub_menu_items"]!.AsArray().Add(customChild.DeepClone());
            fixture.Set([overfull]);
            await Reject<InvalidOperationException>(() => transport.SyncShortcutMenuAsync(ct), "5 项");
            Require(fixture._puts == 2 && JsonNode.DeepEquals(fixture._items![0]!["sub_menu_items"]![4], customChild),
                "Name conflicts and either limit never write the menu.");

            fixture.Set([other.DeepClone()]);
            fixture._badGet = true;
            await Reject<InvalidDataException>(() => transport.SyncShortcutMenuAsync(ct));
            fixture._badGet = false;
            foreach (var broken in new[] { "{}", """{"version":"invalid","menu":{}}""", """{"version":-1,"menu":{}}""",
                                            """{"version":12,"menu":{}}""", """{"menu":{"unknown":[]}}""" })
            {
                fixture._overrideGet = JsonNode.Parse(broken)!.AsObject();
                await Reject<InvalidDataException>(() => transport.SyncShortcutMenuAsync(ct));
            }
            var complete = new JsonObject { ["menu"] = new JsonObject { ["items"] = new JsonArray(installed.DeepClone(), picker.DeepClone()) } };
            fixture._overrideGet = complete;
            Require(!await transport.SyncShortcutMenuAsync(ct), "Accept a complete menu when the platform omits version.");
            complete["version"] = "4294967296";
            Require(!await transport.SyncShortcutMenuAsync(ct), "Read a 64-bit string menu version without rewriting the menu.");
            fixture._overrideGet = null;
            Require(fixture._puts == 2, "An incomplete response cannot erase a remote menu.");

            int firstRead = fixture._gets + 1;
            fixture._onGet = () => { if (fixture._gets > firstRead) fixture.Set([other.DeepClone(), Existing(0)]); };
            await Reject<InvalidOperationException>(() => transport.SyncShortcutMenuAsync(ct), "同步期间");
            fixture._onGet = null;
            Require(fixture._puts == 2 && fixture._items!.Count == 2, "Changes detected during QQ read/merge abort PUT.");

            fixture.Set([other.DeepClone()]);
            fixture._putError = HttpStatusCode.BadRequest;
            await Reject<HttpRequestException>(() => transport.SyncShortcutMenuAsync(ct));
            Require(fixture._items!.Count == 1 && JsonNode.DeepEquals(fixture._items[0], other), "A rejected PUT preserves existing content.");
            fixture._putError = null;

            fixture._loseReply = true;
            fixture._ignorePut = true;
            await Reject<InvalidDataException>(() => transport.SyncShortcutMenuAsync(ct), "回读");
            fixture._ignorePut = false;
            Require(await transport.SyncShortcutMenuAsync(ct), "A successful write is confirmed by GET even without a PUT version.");
            fixture._loseReply = false;
            int affectedWrites = fixture._puts;
            Require(!await transport.SyncShortcutMenuAsync(ct) && fixture._puts == affectedWrites && fixture._items!.Count == 3,
                "An unconfirmed PUT can be retried without inserting anything twice.");

            fixture.Set([other.DeepClone()]);
            using var cancellation = new CancellationTokenSource();
            fixture._onGet = cancellation.Cancel;
            await Reject<OperationCanceledException>(() => transport.SyncShortcutMenuAsync(cancellation.Token));
            fixture._onGet = null;
            await Reject<InvalidOperationException>(() => transport.SyncShortcutMenuAsync(ct, () => false));
            Require(fixture._puts == affectedWrites, "Cancellation or revoked local authorization prevents further writes.");

            fixture.Set([other.DeepClone(), installed.DeepClone(), picker.DeepClone()]);
            Task<bool> Sync(QqShortcutScope scope) => transport.SyncShortcutMenuAsync(ct, scope: scope);
            string[] CurrentCommands() => fixture._items![1]!["sub_menu_items"]!.AsArray()
                .Select(item => item!["send_message"]!.GetValue<string>()).ToArray();
            Require(await Sync(QqShortcutScope.Session) && CurrentCommands().ToHashSet().SetEquals(
                ["截图", "动作列表", "启动本会话", "注销本会话", "重启本会话"]) &&
                JsonNode.DeepEquals(fixture._items![0], other) && (string?)fixture._items[2]!["send_message"] == "当前会话"
                && !await Sync(QqShortcutScope.Session),
                "Global shortcuts migrate in place to the session commands without altering other menus.");
            Require(await Sync(QqShortcutScope.PrimarySession) && CurrentCommands().ToHashSet().SetEquals(
                ["我的ID", "当前会话", "动作列表", "截图"]) && fixture._items!.Count == 2,
                "The primary session removes RDP controls and extra pickers.");
            var primary = fixture._items!.DeepClone().AsArray();
            primary[1]!["sub_menu_items"]!.AsArray().Add(customChild.DeepClone());
            fixture.Set(primary);
            int beforeScopeConflict = fixture._puts;
            await Reject<InvalidOperationException>(() => Sync(QqShortcutScope.Global), "5 项");
            Require(fixture._puts == beforeScopeConflict && JsonNode.DeepEquals(fixture._items![1]!["sub_menu_items"]![4], customChild),
                "When a new layout cannot fit beside a custom submenu, leave the remote menu untouched.");
            primary[1]!["sub_menu_items"]!.AsArray().RemoveAt(4);
            fixture.Set(primary);
            Require(await Sync(QqShortcutScope.Global) && CurrentCommands().ToHashSet().SetEquals(
                ["截图", "动作列表", "启动RDP", "注销RDP", "重启RDP"]) && JsonNode.DeepEquals(fixture._items![0], other),
                "Switching a scoped app back to global removes its scope-only shortcuts.");
            var legacy = JsonNode.Parse("""{"type":"menu","name":"SoulLink","sub_menu_items":[{"type":"send_message","name":"会话状态","send_message":"状态"}]}""")!;
            fixture.Set([other.DeepClone(), legacy]);
            Require(await Sync(QqShortcutScope.Global) && (string?)fixture._items![1]!["name"] == "⚙SoulLink" &&
                CurrentCommands()[0] == "截图" && CurrentCommands().Length == 5 &&
                JsonNode.DeepEquals(fixture._items[0], other) && !await Sync(QqShortcutScope.Global),
                "Upgrade an installed plain-text SoulLink menu in place while retaining unrelated menus.");
            var oldItems = installed.DeepClone().AsObject();
            oldItems["sub_menu_items"]![4] = new JsonObject { ["name"] = "✔ 确认注销", ["type"] = "send_message", ["send_message"] = "确认注销" };
            fixture.Set([other.DeepClone(), oldItems, legacyPicker!.DeepClone(), Existing(1), Existing(2),
                Existing(3), Existing(4), Existing(5), Existing(6), Existing(7)]);
            Require(await Sync(QqShortcutScope.Global) && fixture._items!.Count == 10 &&
                JsonNode.DeepEquals(fixture._items[2], expectedPicker) && JsonNode.DeepEquals(fixture._items[0], other) &&
                CurrentCommands().Length == 5 && CurrentCommands().Contains("重启RDP") && !CurrentCommands().Contains("确认注销") &&
                !await Sync(QqShortcutScope.Global), "The 1.1.8 picker and restart button upgrade in place within both menu limits.");
            fixture.Set([installed.DeepClone(), new JsonObject { ["name"] = "选会话", ["type"] = "link", ["link"] = "https://example.test/custom" }]);
            int beforePickerConflict = fixture._puts;
            await Reject<InvalidOperationException>(() => Sync(QqShortcutScope.Global), "同名");
            Require(fixture._puts == beforePickerConflict, "A third-party picker with the same label is not overwritten.");
            Console.WriteLine("QQ native C2C menu sync passed OAuth, scope migration, merge, limits, conflicting changes, cancellation and idempotent retry.");
        }
        finally { await transport.StopAsync(); }
    }

    private void Set(JsonArray items)
    {
        _items = items;
        _version++;
    }

    private static JsonObject Existing(int index) => new() { ["name"] = "原有" + index, ["type"] = "link", ["link"] = "https://example.test/" };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri is not { Scheme: "https", Host: "api.bot.qq.com" } uri)
            throw new InvalidOperationException("Unexpected HTTP host.");
        if (uri.AbsolutePath == "/app/getAppAccessToken" && request.Method == HttpMethod.Post)
            return Reply(new { access_token = "fixture-menu-" + ++_oauth, expires_in = 3600 });
        Require(uri.AbsolutePath == "/v2/menu" && request.Headers.Authorization?.Scheme == "QQBot"
            && request.Headers.GetValues("X-Union-Appid").Single() == appId, "Menu uses app-scoped Tencent QQ OAuth.");
        if (request.Method == HttpMethod.Get)
        {
            Require(request.Content == null, "Menu GET has no body.");
            _gets++;
            if (_unauthorizedGet)
            {
                _unauthorizedGet = false;
                return Reply(new { code = 401 }, HttpStatusCode.Unauthorized);
            }
            _onGet?.Invoke();
            if (_badGet) return Reply(new { version = _version, menu = "unknown representation" });
            if (_overrideGet != null) return Reply(_overrideGet);
            if (_items == null) return Reply(new { menu = new JsonObject() });
            return Reply(new { version = _version, menu = _items == null ? null : new { items = _items } });
        }
        Require(request.Method == HttpMethod.Put && request.Content != null, "Menu replacement uses PUT.");
        _puts++;
        var payload = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
        if (_putError is { } error) return Reply(new { code = 40030020 }, error);
        if (!_ignorePut) Set(payload!["menu"]!["items"]!.DeepClone().AsArray());
        return _loseReply ? Reply(new { code = 0 }) : Reply(new { version = _version });
    }

    private static HttpResponseMessage Reply(object payload, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = JsonContent.Create(payload) };

    private static async Task Reject<T>(Func<Task> action, string? message = null) where T : Exception
    {
        try { await action(); }
        catch (T ex) when (message == null || ex.Message.Contains(message, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected menu rejection.");
    }

    private static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
