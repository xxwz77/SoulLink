using System;
using System.Collections;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using SoulLink.Models;
using SoulLink.Plugins;
using SoulLink.RemoteProtocol;
using SoulLink.Services;

namespace SoulLink.MoraVerify;

internal static partial class MiyousheHttpCheck
{
    private const string AccountName = "official-data-fixture";
    private const string FixtureToken = "official-data-web-fixture";
    private const string DomesticUid = "100000123";
    private const string GlobalUid = "800000123";

    internal static async Task<int> RunAsync()
    {
        string root = System.IO.Directory.CreateTempSubdirectory("soullink-official-http-").FullName;
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", System.IO.Path.Combine(root, "config.json"));
        Require(AppIdentity.DataDir == root && ConfigStore.ConfigPath.StartsWith(root, StringComparison.Ordinal),
            "测试必须使用隔离配置和数据库");
        var config = new AppConfig { Accounts = [new Account { Id = "fixture-id", UserName = AccountName }] };
        config.Settings.WebAuthToken = FixtureToken;
        config.Settings.RemoteControlAccountIds = ["fixture-id"];
        typeof(App).GetProperty(nameof(App.Config))!.SetValue(null, config);
        var original = MiyousheStore.Shared;
        var store = new MiyousheStore(() => System.IO.Path.Combine(root, "fixture.db"));
        MiyousheStore.Shared = store;
        using var modules = new ModuleFixture();
        using var calendar = new HttpClient(new CalendarReply());
        var sign = new SignReply();
        MiyousheService.RegionClientFactoryForTest = (salt, region) => new MiyousheClient(salt, calendar, region);
        MiyousheBatchService.ClientFactoryForTest = (_, region) => sign;
        MiyousheBatchService.PacingForTest = _ => Task.CompletedTask;
        try
        {
            foreach (var (uid, roleRegion, region) in new[] { (DomesticUid, "cn_gf01", "cn"), (GlobalUid, "os_asia", "os") })
            {
                await store.SaveRoleAsync(new(AccountName, uid, roleRegion, region, 60), "{}", 1);
                await store.SaveLedgerMonthAsync(new(AccountName, uid, "2026-12", region == "cn" ? 11 : 22, 300,
                    null, null, null, null, "{}", "ys_ledger/monthInfo", 1));
                await MiyousheCredentialStore.SaveAsync(AccountName, region, new MiyousheCredential
                {
                    AccountId = region == "cn" ? FixtureUid : "fixture-os", CookieToken = "offline-fixture",
                    SToken = region == "cn" ? "v2_offline" : "", Mid = region == "cn" ? "test-mid" : "",
                    DeviceId = Guid.NewGuid().ToString("N")
                });
            }
            using var http = StartHttp();
            await CheckRoutingAsync(http, modules);
            await CheckRegionDataAsync(http);
            await CheckBatchesAsync(http, sign);
            await CheckConfirmationAsync(http);
            await CheckCommunityAsync();
            await CheckCommunityQrAsync();
            CheckCloudRoutes(config);
            Console.WriteLine("PASS: 官方数据实际回环 HTTP、双区服门禁与角色/札记/登录/日历、签到设置、后台批次和转发权限");
            return 0;
        }
        finally
        {
            sign.Release.TrySetResult();
            WebServer.Stop();
            MiyousheService.RegionClientFactoryForTest = null;
            MiyousheBatchService.ClientFactoryForTest = null;
            MiyousheBatchService.PacingForTest = null;
            ConfigStore.Flush();
            store.CloseForTest();
            MiyousheStore.Shared = original;
            System.IO.Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckRoutingAsync(HttpClient http, ModuleFixture modules)
    {
        const string roles = "/api/miyoushe/roles?user=" + AccountName;
        await GetAsync(http, roles + "&region=cn", 403);
        await GetAsync(http, roles + "&region=x", 400);
        await GetAsync(http, roles + "&region=cn&region=os", 400);
        await GetAsync(http, "/api/miyoushe/roles?user=unknown&region=cn", 403);
        var empty = await GetAsync(http, "/api/status");
        Require(empty["modules"]?["miyoushe"]?.GetValue<bool>() == false, "未启用模块的状态必须为 false");

        modules.Enable("cn");
        await GetAsync(http, roles + "&region=cn");
        var locked = await GetAsync(http, roles + "&region=os", 403);
        Require(locked["code"]?.GetValue<string>() == "module_disabled", "未启用区服的错误须可识别");
        modules.Enable("os");
        var status = await GetAsync(http, "/api/sessions");
        var mobile = status["modules"]!;
        Require(mobile["miyoushe"]!.GetValue<bool>() && mobile["hoyolab"]!.GetValue<bool>() &&
            !mobile["primarySessionRemote"]!.GetValue<bool>(), "本地模块投影不同模块独立");
        var remote = await WebServer.RemoteOverviewAsync(false, false, false);
        Require(JsonNode.DeepEquals(mobile, remote["modules"]), "云端白名单只有明确投影的模块状态");
        var legacy = typeof(WebServer).GetMethod("ProjectRemoteModules", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [null]) as JsonObject;
        Require(legacy != null && legacy.Count == 3 && legacy.All(item => item.Value!.GetValue<bool>() == false),
            "旧快照模块缺省为 false");
    }

    private static async Task CheckRegionDataAsync(HttpClient http)
    {
        string queryOs = "?user=" + AccountName + "&region=os";
        string queryCn = "?user=" + AccountName + "&region=cn";
        var globalRoles = await GetAsync(http, "/api/miyoushe/roles" + queryOs);
        Require(globalRoles["roles"]!.AsArray().Single()!["gameUid"]!.GetValue<string>() == GlobalUid, "国际服角色隔离");
        var domesticRoles = await GetAsync(http, "/api/miyoushe/roles" + queryCn);
        Require(domesticRoles["roles"]!.AsArray().Single()!["gameUid"]!.GetValue<string>() == DomesticUid, "国服角色隔离");
        await PostAsync(http, "/api/miyoushe/roles", new { account = AccountName, region = "os", gameUid = DomesticUid }, 403);
        var set = await PostAsync(http, "/api/miyoushe/roles", new { account = AccountName, region = "os", gameUid = GlobalUid });
        Require(set["defaultRole"]!.GetValue<string>() == GlobalUid && MiyousheService.GetDefaultRole(AccountName, "cn") == "",
            "设置国际服默认角色不改国服默认角色");
        await PostAsync(http, "/api/miyoushe/roles", new { user = AccountName, account = AccountName, region = "cn" }, 400);
        var history = await GetAsync(http, $"/api/miyoushe/history?account={AccountName}&uid={GlobalUid}");
        Require(history["region"]!.GetValue<string>() == "os" && history["months"]![0]!["primogems"]!.GetValue<int>() == 22,
            "旧历史调用从当前账号已验证角色推导区服");
        await GetAsync(http, $"/api/miyoushe/history?account={AccountName}&uid={GlobalUid}&region=cn", 403);
        var income = await GetAsync(http, "/api/miyoushe/diary-income" + queryOs + "&gameUid=" + GlobalUid);
        Require(income["gameUid"]!.GetValue<string>() == GlobalUid && income["periods"]!.AsArray().Count == 4, "札记摘要具备四个期间");
        var login = await GetAsync(http, "/api/miyoushe/login/status" + queryOs);
        Require(login["Uid"]!.GetValue<string>() == "fixture-os", "登录状态依照当前区服");
        var calendar = await GetAsync(http, "/api/miyoushe/sign/calendar" + queryOs + "&uid=" + GlobalUid);
        Require(calendar["rewards"]![0]!["name"]!.GetValue<string>() == "测试奖励", "真实日历处理使用隔离官方回包");
        await GetAsync(http, "/api/miyoushe/sign/calendar" + queryCn + "&uid=" + GlobalUid, 403);

        await PostAsync(http, "/api/miyoushe/sign/settings", new
            { user = AccountName, region = "os", signProjects = new[] { "share@cn" } }, 400);
        await PostAsync(http, "/api/miyoushe/sign/settings", new { user = AccountName, region = "os",
            accountSignEnabled = false, signProjects = new[] { "hk4e_global@os" } });
        var preferences = await PostAsync(http, "/api/miyoushe/sign/settings", new
            { account = AccountName, region = "cn", accountSignEnabled = true, signProjects = new[] { "hkrpg_cn@cn", "share@cn" } });
        Require(preferences["projects"]!.AsArray().Any(project =>
            project?["id"]?.GetValue<string>() == "share@cn" && project["automatic"]!.GetValue<bool>() == false), "酒馆分项按手动项目返回");
        var osPreferences = await GetAsync(http, "/api/miyoushe/sign/settings" + queryOs);
        Require(!osPreferences["accountEnabled"]!.GetValue<bool>() && osPreferences["projects"]!.AsArray().All(project =>
            project?["id"]?.GetValue<string>()?.EndsWith("@os", StringComparison.Ordinal) == true), "两区服独立保存签到偏好");
    }

    private static async Task CheckBatchesAsync(HttpClient http, SignReply sign)
    {
        const string route = "/api/miyoushe/sign/run";
        var settings = await GetAsync(http, "/api/miyoushe/sign/settings?user=" + AccountName + "&region=cn");
        await PostAsync(http, route, new { account = AccountName, region = "cn", background = true }, 409);
        var payload = new { account = AccountName, region = "cn", background = true,
            loginRevision = settings["loginRevision"]!.GetValue<string>(), forumId = settings["forumId"]!.GetValue<string>(),
            signProjects = new[] { "hkrpg_cn@cn", "share@cn" } };
        var first = await PostAsync(http, route, payload);
        string id = first["batchId"]!.GetValue<string>();
        Require(first["accepted"]!.GetValue<bool>() && Guid.TryParseExact(id, "N", out _), "手动接口立即返回批次");
        await sign.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var repeat = await PostAsync(http, route, payload);
        Require(repeat["batchId"]!.GetValue<string>() == id, "同一账号同一区服并发复用批次");
        string logs = $"/api/miyoushe/sign/logs?user={AccountName}&batchId={id}&limit=30&region=";
        Require((await GetAsync(http, logs + "cn"))["items"]!.AsArray().Count == 0, "终态前批次日志不可见");
        sign.Release.TrySetResult();
        await WaitForBatchAsync();
        var global = await GetAsync(http, logs + "os");
        Require(global["items"]!.AsArray().Count == 0 && sign.Count == 1, "批次与区服过滤且未重复发送官方任务");

        async Task WaitForBatchAsync()
        {
            for (int i = 0; i < 80; i++)
            {
                var rows = (await GetAsync(http, logs + "cn"))["items"]!.AsArray();
                if (rows.Count == 0) { await Task.Delay(25); continue; }
                Require(rows.All(row => row!["BatchId"]!.GetValue<string>() == id) &&
                    rows.Any(row => row!["TaskId"]!.GetValue<string>() == "hkrpg_cn@cn" && row["State"]!.GetValue<string>() == "success") &&
                    rows.Any(row => row!["TaskId"]!.GetValue<string>() == "share@cn" && row["State"]!.GetValue<string>() == "unverified")
                    && sign.ShareReads == 1, "终态一次提交，获取分享配置不能判定为已完成分享");
                return;
            }
            throw new InvalidOperationException("隔离签到批次无终态");
        }
    }

    private static void CheckCloudRoutes(AppConfig config)
    {
        string read = $"/api/miyoushe/history";
        Require(RemoteFeatureRoutes.TryMatch("GET", read, out var route) &&
            RemoteFeatureRoutes.TryNormalizeQuery(route, $"?account={AccountName}&region=os&uid={GlobalUid}", out _, out var local) &&
            WebServer.CheckRemoteFeatureTarget(route, local, default, out _) &&
            !RemoteFeatureRoutes.TryNormalizeQuery(route, "?account=fixture&region=invalid", out _, out _) &&
            !RemoteFeatureRoutes.TryNormalizeQuery(route, "?user=fixture&region=os", out _, out _), "转发只读账号和区服匹配");
        Require(RemoteFeatureRoutes.TryMatch("POST", "/api/miyoushe/sign/settings", out route), "转发写入白名单");
        foreach (var alias in new[] { "account", "user" })
        {
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(new Dictionary<string, string>
                { [alias] = AccountName, ["region"] = "os" }));
            Require(WebServer.CheckRemoteFeatureTarget(route, new Dictionary<string, string>(), json.RootElement, out _),
                "同一目标仅一个兼容别名");
            config.Settings.RemoteControlAccountIds = [];
            Require(!WebServer.CheckRemoteFeatureTarget(route, new Dictionary<string, string>(), json.RootElement, out _),
                "转发设置须验证本机账号远控权限");
            config.Settings.RemoteControlAccountIds = ["fixture-id"];
        }
        using var forged = JsonDocument.Parse("{\"account\":\"official-data-fixture\",\"USER\":\"another\",\"region\":\"os\"}");
        Require(!WebServer.CheckRemoteFeatureTarget(route, new Dictionary<string, string>(), forged.RootElement, out _), "拒绝歧义账号");
    }

    internal static HttpClient StartHttp()
    {
        using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        WebServer.Apply(port);
        Require(WebServer.RunningPort == port, "测试 HTTP 回环端口未启动");
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        http.DefaultRequestHeaders.Add("Cookie", "soullink_sid=" + FixtureToken);
        return http;
    }

    private static async Task<JsonNode> GetAsync(HttpClient http, string path, int status = 200)
    {
        using var response = await http.GetAsync(path);
        return await ReadAsync(response, path, status);
    }

    private static async Task<JsonNode> PostAsync(HttpClient http, string path, object body, int status = 200)
    {
        using var response = await http.PostAsJsonAsync(path, body);
        return await ReadAsync(response, path, status);
    }

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response, string path, int status)
    {
        string body = await response.Content.ReadAsStringAsync();
        Require((int)response.StatusCode == status, $"{path} HTTP {(int)response.StatusCode}, expected {status}: {body}");
        return JsonNode.Parse(body)!;
    }

    private static void Require(bool value, string error)
    {
        if (!value) throw new InvalidOperationException(error);
    }

    private sealed class CalendarReply : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.Host != "sg-hk4e-api.hoyolab.com")
                throw new InvalidOperationException("日历使用了错误的官方区服");
            object data = request.RequestUri.AbsolutePath.EndsWith("/home", StringComparison.Ordinal)
                ? new { month = 12, awards = new[] { new { name = "测试奖励", icon = "", cnt = 1 } } }
                : new { today = "2026-12-01", total_sign_day = 1, is_sign = true };
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = JsonContent.Create(new { retcode = 0, data }) });
        }
    }

    private sealed class SignReply : IMiyousheTaskClient
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Count;
        internal int ShareReads;

        public async Task<MiyousheTaskExecution> GameAsync(string batch, string account, MiyousheCredential credential,
            MiyousheGameProfile game, string date, CancellationToken ct)
        {
            Interlocked.Increment(ref Count);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new(batch, account, game.Region, MiyousheSignPreferences.ProjectId(game), "", "success", 0,
                "隔离请求已确认", 1, 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        public async Task<MiyousheTaskExecution> CommunityAsync(string batch, string account, MiyousheCredential credential,
            MiyousheCommunityProfile task, IReadOnlyList<string> forums, int maxRetries, int baseBackoff,
            Func<int, Task> delay, CancellationToken ct)
        {
            using var http = new HttpClient(new FixtureHandler((request, _) =>
            {
                string path = request.RequestUri!.PathAndQuery;
                if (path == MissionUrl) return Missions(61, 0);
                if (path.StartsWith(PostUrl, StringComparison.Ordinal)) return Posts();
                if (path == "/apihub/api/getShareConf?entity_id=11&entity_type=1")
                {
                    Interlocked.Increment(ref ShareReads);
                    return Reply(new { });
                }
                throw new InvalidOperationException("非预期酒馆操作");
            }));
            return await new MiyousheTaskClient(http, task.Region)
                .CommunityAsync(batch, account, credential, task, forums, maxRetries, baseBackoff, delay, ct);
        }
    }

    // The fixture exercises the production module lookup without signing in to an online service.
    internal sealed class ModuleFixture : IDisposable
    {
        private const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags PrivateInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        private readonly FieldInfo _sessionField = typeof(RemoteLink).GetField("_activeAccount", PrivateStatic)!;
        private readonly IDictionary _slots = (IDictionary)typeof(DesktopPlugins).GetField("InstalledModules", PrivateStatic)!.GetValue(null)!;
        private readonly List<ActiveModule> _modules = [];
        private readonly object _session;

        internal ModuleFixture()
        {
            Require(_sessionField.GetValue(null) == null && _slots.Count == 0, "模块夹具仅允许在隔离进程运行");
            var profile = typeof(RemoteLink).GetField("_profile", PrivateStatic)!.GetValue(null);
            _session = Activator.CreateInstance(_sessionField.FieldType, profile, new Uri("https://127.0.0.1"), "fixture");
            _sessionField.SetValue(null, _session);
        }

        internal void Enable(string region)
        {
            var module = new ActiveModule(region == "cn" ? MiyousheModules.DomesticId : MiyousheModules.OverseasId);
            var definition = NewPluginObject("Definition", module.Id, module.Id, null);
            var slot = NewPluginObject("PluginSlot", definition);
            var bundle = NewPluginObject("Bundle", null, null, module, null, null, null);
            var active = NewPluginObject("ActivePlugin", bundle, _session);
            slot.GetType().GetField("active", PrivateInstance)!.SetValue(slot, active);
            _slots.Add(module.Id, slot);
            _modules.Add(module);
        }

        private static object NewPluginObject(string name, params object[] args)
            => Activator.CreateInstance(typeof(DesktopPlugins).GetNestedType(name, BindingFlags.NonPublic)!, args)!;

        public void Dispose()
        {
            foreach (var module in _modules)
            {
                _slots.Remove(module.Id);
                module.StopAsync().GetAwaiter().GetResult();
            }
            var lifetime = (CancellationTokenSource)_session.GetType().GetField("Lifetime", PrivateInstance)!.GetValue(_session)!;
            lifetime.Dispose();
            _sessionField.SetValue(null, null);
        }

        private sealed class ActiveModule(string id) : IOfficialDataModule
        {
            private readonly CancellationTokenSource _lifetime = new();
            public string Id => id;
            public CancellationToken ActivityToken => _lifetime.Token;
            public void Start() { }
            public Task StopAsync() { _lifetime.Cancel(); _lifetime.Dispose(); return Task.CompletedTask; }
            public FrameworkElement CreateLobbyView() => throw new InvalidOperationException();
            public void SetLobbyViewActive(FrameworkElement view, bool active) { }
        }
    }
}
