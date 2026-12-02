using System.Globalization;
using System.Net;
using System.Text.Json;
using SoulLink.Services;

namespace SoulLink.MoraVerify;

internal static class HoYoLabCheck
{
    private const string OsAccount = "ho-yolab-fixture";
    private const string CnAccount = "mi-you-she-fixture";
    private const string OsUid = "800000123";
    private const string CnUid = "100000123";
    private const string OsCookies = "account_id_v2=os-fixture; cookie_token_v2=os-fixture-token";

    internal static async Task<int> RunAsync()
    {
        string root = Directory.CreateTempSubdirectory("soullink-hoyolab-check-").FullName;
        Environment.SetEnvironmentVariable("SOULLINK_DATA_DIR", root);
        Environment.SetEnvironmentVariable("SOULLINK_CONFIG", Path.Combine(root, "config.json"));
        Expect(AppIdentity.DataDir == root && ConfigStore.ConfigPath == Path.Combine(root, "config.json"),
            "测试凭据、配置和数据库必须隔离");

        var originalStore = MiyousheStore.Shared;
        var store = new MiyousheStore(() => Path.Combine(root, "miyoushe-fixture.db"));
        MiyousheStore.Shared = store;
        using var os = new FixtureHttp(true);
        using var cn = new FixtureHttp(false);
        using var osHttp = new HttpClient(os, disposeHandler: false);
        using var cnHttp = new HttpClient(cn, disposeHandler: false);
        var osClient = new MiyousheClient("", osHttp, "os");
        osClient.ConfigureTestDelay(0);
        MiyousheService.RegionClientFactoryForTest = (salt, region) => new MiyousheClient(salt,
            region == "os" ? osHttp : cnHttp, region);
        MiyousheService.DelayForTest = _ => Task.CompletedTask;
        DateTime now = new DateTimeOffset(2026, 12, 1, 16, 0, 0, TimeSpan.FromHours(8)).LocalDateTime;
        MiyousheService.LedgerNowForTest = () => now;

        try
        {
            var credential = MiyousheImporter.BuildCredential(new MiyousheImporter.Target("", OsCookies), "os");
            os.Mode = ReplyMode.Rejected;
            await ExpectThrowsAsync<MiyousheRequestException>(() => MiyousheService.BindOverseasAsync(OsAccount, credential, default),
                "已失效的登录不能绑定");
            os.Mode = ReplyMode.ForeignRole;
            await ExpectThrowsAsync<InvalidDataException>(() => MiyousheService.BindOverseasAsync(OsAccount, credential, default),
                "国际服角色接口返回跨区角色时拒绝绑定");
            Expect(!File.Exists(MiyousheCredentialStore.PathFor(OsAccount, "os")) && MiyousheService.RegionFor(OsAccount) == "cn" &&
                (await store.QueryRolesAsync(OsAccount)).Count == 0, "失败的验证不能留下地区、凭据或角色");

            os.Mode = ReplyMode.NoRole;
            await MiyousheService.BindOverseasAsync("no-role-fixture", credential, default);
            var empty = await MiyousheService.GetRolesForUiAsync("no-role-fixture");
            Expect(MiyousheService.RegionFor("no-role-fixture") == "os" && empty.Roles.Count == 0 &&
                MiyousheService.GetDefaultRole("no-role-fixture").Length == 0, "合法空角色列表仍可验证账号");

            os.Mode = ReplyMode.Normal;
            await MiyousheService.BindOverseasAsync(OsAccount, credential, default);
            string encrypted = await File.ReadAllTextAsync(MiyousheCredentialStore.PathFor(OsAccount, "os"));
            var osRoles = await MiyousheService.GetRolesForUiAsync(OsAccount);
            Expect(MiyousheService.RegionFor(OsAccount) == "os" && osRoles.Roles.Single().GameUid == OsUid &&
                MiyousheService.GetDefaultRole(OsAccount) == OsUid && encrypted.StartsWith("dpapi:", StringComparison.Ordinal),
                "验证过的国际服账号保存为密文并选中其唯一原神角色");
            int roleRequests = os.RequestCount;
            Expect(!MiyousheService.SaveDefaultRole(OsAccount, CnUid, "cn") && MiyousheService.GetDefaultRole(OsAccount) == OsUid,
                "切服前取到的旧角色列表不能覆盖当前账号的角色选择");
            Expect(!await MiyousheService.SetDefaultRoleAsync(OsAccount, CnUid), "错误的角色不能设为默认");
            var wrongDefault = await MiyousheService.RefreshDailyMoraAsync(OsAccount, CnUid, default);
            Expect(wrongDefault.state == "changed" && os.RequestCount == roleRequests, "拒绝向接口发送其他角色的札记请求");

            var summary = await MiyousheService.RefreshDailyMoraAsync(OsAccount, OsUid, default);
            Expect(summary.ok && summary.summaryAt is DateTime, "国际服札记摘要入库");
            var details = await MiyousheService.RefreshMoraDetailsAsync(OsAccount, OsUid, summary.summaryAt.Value, default);
            Expect(details.ok && os.SawSecondDetailPage, "国际服摩拉读取了下一页");
            var overseas = await store.QueryAsync(OsAccount);
            Expect(overseas.Days.Any(row => row.Kind == 0 && row.Mora == 50) &&
                overseas.Entries.Where(row => row.Kind == 2).Sum(row => row.Num) == 50 &&
                overseas.Entries.All(row => row.GameUid == OsUid && row.Region == "os_asia"), "国际服摘要和逐笔流水归属同一角色");
            var history = await store.QueryMonthlyHistoryAsync(OsAccount, OsUid);
            Expect(history.SequenceEqual(new MiyousheMonthlyIncome[]
            {
                new("2026-10", 10, 100), new("2026-11", 11, 110), new("2026-12", null, 500)
            }), "国际服和国服使用同一历史归档，过去月份只请求汇总");

            os.Mode = ReplyMode.WrongLedgerUid;
            await ExpectThrowsAsync<InvalidDataException>(() => osClient.PullLedgerMonthInfoAsync(OsAccount, credential,
                osRoles.Roles[0], new DateTime(2026, 12, 1), null, default, new DateTimeOffset(now)), "拒绝接口返回的错误札记角色");
            os.Mode = ReplyMode.Normal;

            var nextMorning = new DateTimeOffset(2026, 12, 2, 1, 30, 0, TimeSpan.FromHours(8));
            os.CurrentMora = 80;
            Expect(!await osClient.PullLedgerMonthInfoAsync(OsAccount, credential, osRoles.Roles[0],
                nextMorning.Date, nextMorning.Date.AddDays(-1), default, nextMorning),
                "凌晨接口缺少昨日金额时保留待校对状态");
            var nextDays = (await store.QueryAsync(OsAccount)).Days.Where(row => row.Kind == 0).ToDictionary(row => row.Day);
            Expect(nextDays["2026-12-01"].Mora == 50 && nextDays["2026-12-02"].Mora == 80,
                "今日金额不能覆盖此前已确认的昨日金额");

            await MiyousheCredentialStore.SaveAsync(CnAccount, new MiyousheCredential
            {
                DeviceId = "fixture-device", AccountId = "cn-fixture", CookieToken = "cn-fixture-token"
            });
            App.Config.Settings.MiyousheDefaultRole[CnAccount] = CnUid;
            var domesticResult = await MiyousheService.RunForAccountAsync(CnAccount, false, true, default, expectedLedgerUid: CnUid);
            var domestic = await store.QueryAsync(CnAccount);
            Expect(domesticResult.ok && cn.SawRoleList && cn.SawSecondDetailPage &&
                domestic.Entries.Where(row => row.Kind == 2).Sum(row => row.Num) == 50 &&
                domestic.Entries.All(row => row.GameUid == CnUid && row.Region == "cn_gf01"), "国服继续走已有角色和札记请求");
            Console.WriteLine("PASS HoYoLAB 绑定、跨区与错误角色拒绝、国际服札记分页及国服回归");
            return 0;
        }
        finally
        {
            ConfigStore.Flush();
            osClient.ConfigureTestDelay(2000);
            MiyousheService.ResetTest();
            MiyousheService.RegionClientFactoryForTest = null;
            store.CloseForTest();
            MiyousheStore.Shared = originalStore;
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task ExpectThrowsAsync<TException>(Func<Task> work, string message) where TException : Exception
    {
        try { await work(); }
        catch (TException) { return; }
        throw new InvalidOperationException(message);
    }

    private enum ReplyMode { Normal, Rejected, ForeignRole, NoRole, WrongLedgerUid }

    private sealed class FixtureHttp(bool overseas) : HttpMessageHandler
    {
        internal ReplyMode Mode { get; set; }
        internal int CurrentMora { get; set; } = 50;
        internal int RequestCount { get; private set; }
        internal bool SawSecondDetailPage { get; private set; }
        internal bool SawRoleList { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestCount++;
            var uri = request.RequestUri;
            var query = uri.Query[1..].Split('&').Select(pair => pair.Split('=', 2)).ToDictionary(pair => pair[0],
                pair => Uri.UnescapeDataString(pair[1]), StringComparer.Ordinal);
            string uid = overseas ? OsUid : CnUid;
            string region = overseas ? "os_asia" : "cn_gf01";
            string cookie = request.Headers.GetValues("Cookie").Single();
            Expect(uri.Scheme == "https" && request.Method == HttpMethod.Get, "请使用 HTTPS GET 请求");
            Expect(overseas
                ? !request.Headers.Contains("DS") && cookie == OsCookies
                : request.Headers.Contains("DS") && cookie.Contains("cookie_token_v2=cn-fixture-token", StringComparison.Ordinal),
                "按各区服分别使用 Cookie 和 DS 签名");

            if (uri.AbsolutePath == "/binding/api/getUserGameRolesByCookie")
            {
                SawRoleList = true;
                Expect(uri.Host == (overseas ? "sg-public-api.hoyolab.com" : "api-takumi.mihoyo.com") &&
                    query.Count == 1 && query["game_biz"] == (overseas ? "hk4e_global" : "hk4e_cn"),
                    "区服角色域名和参数不符");
                if (Mode == ReplyMode.Rejected) return Reply(new { retcode = -100, data = new { } });
                if (Mode == ReplyMode.NoRole) return Success(new { list = Array.Empty<object>() });
                if (Mode == ReplyMode.ForeignRole) { uid = CnUid; region = "cn_gf01"; }
                return Success(new { list = new[] { new { game_uid = uid, region, nickname = "Fixture", level = 60 } } });
            }

            string info = overseas ? "/event/ysledgeros/month_info" : "/event/ys_ledger/monthInfo";
            string detail = overseas ? "/event/ysledgeros/month_detail" : "/event/ys_ledger/monthDetail";
            bool isDetail = uri.AbsolutePath == detail;
            Expect(uri.Host == (overseas ? "sg-hk4e-api.hoyolab.com" : "hk4e-api.mihoyo.com") &&
                (uri.AbsolutePath == info || isDetail), "区服札记域名和路径不符");
            int month = int.Parse(query["month"], CultureInfo.InvariantCulture);
            Expect(query.Count == (overseas ? 4 : 3) + (isDetail ? 3 : 0) && month is >= 10 and <= 12 &&
                (!isDetail || month == 12) &&
                query[overseas ? "uid" : "bind_uid"] == uid && query[overseas ? "region" : "bind_region"] == region &&
                (!overseas || query["lang"] == "zh-cn"), "区服札记参数不符");
            if (!isDetail)
            {
                if (month != 12)
                    return Success(new { uid, region, data_month = month,
                        month_data = new { current_primogems = month, current_mora = month * 10 } });
                return Success(new
                {
                    uid = Mode == ReplyMode.WrongLedgerUid ? CnUid : uid, region, data_month = 12,
                    month_data = new { current_mora = 500 }, day_data = new { current_mora = CurrentMora, current_primogems = 7 }
                });
            }

            int page = int.Parse(query[overseas ? "current_page" : "page"], CultureInfo.InvariantCulture);
            string kind = query["type"];
            Expect(kind is "1" or "2" && query[overseas ? "page_size" : "limit"] == "20", "分页所用参数不符");
            if (kind == "2" && page == 2) SawSecondDetailPage = true;
            object[] entries = kind == "2" && page <= 2
                ? [new { time = $"12/01 11:0{3 - page}:00", action = "委托奖励", action_id = 5, num = page == 1 ? 30 : 20 }]
                : [];
            return overseas ? Success(new { uid, region, data_month = 12, current_page = page, list = entries })
                : Success(new { uid, region, data_month = 12, page, list = entries });
        }

        private static Task<HttpResponseMessage> Success(object data) => Reply(new { retcode = 0, data });
        private static Task<HttpResponseMessage> Reply(object envelope) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(envelope))
        });
    }
}
