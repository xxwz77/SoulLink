using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    public sealed record MiyousheQrSession(string Session, string Account, string Status,
        string QrPngBase64, string Detail, string Uid = "", string AidMasked = "");
    internal sealed record MiyousheReply(int Retcode, string Message, JsonElement Data, string[] Cookies);
    internal sealed class MiyousheRequestException : Exception
    {
        internal int Retcode { get; }
        internal bool RequiresLogin => IsLoginError(Retcode);
        internal bool IsRisk => Retcode is 1034 or 10035 or 5003 or 10041 or 429 or 403;
        internal static bool IsLoginError(int code) => code is -100 or -10001 or 401;
        internal static string StateFor(Exception error) => error switch
        {
            MiyousheRequestException { RequiresLogin: true } => "needs_login",
            MiyousheRequestException { IsRisk: true } => "risk",
            _ => "failed"
        };
        internal MiyousheRequestException(int code, string message) : base(message) { Retcode = code; }
    }

    /// <summary>纯 HTTP 扫码与旅行者札记客户端；永不记录请求 Cookie 或响应 Set-Cookie。</summary>
    internal sealed partial class MiyousheClient
    {
        internal const string CreateQrUrl = "https://passport-api.miyoushe.com/account/ma-cn-passport/web/createQRLogin";
        internal const string QueryQrUrl = "https://passport-api.miyoushe.com/account/ma-cn-passport/web/queryQRLoginStatus";
        internal const string RolesUrl = "https://api-takumi.mihoyo.com/binding/api/getUserGameRolesByCookie?game_biz=hk4e_cn";
        internal const string SignInfoUrl = "https://api-takumi.mihoyo.com/event/luna/hk4e/info";
        internal const string SignUrl = "https://api-takumi.mihoyo.com/event/luna/hk4e/sign";
        internal const string MonthInfoUrl = "https://hk4e-api.mihoyo.com/event/ys_ledger/monthInfo";
        internal const string MonthDetailUrl = "https://hk4e-api.mihoyo.com/event/ys_ledger/monthDetail";
        private static readonly HttpClient DefaultHttp = CreateHttp();
        private static int _pageDelayMs = 2000;
        private readonly HttpClient _http;
        private readonly string _salt;
        private readonly string _region;
        internal MiyousheClient(string salt, HttpClient? http = null, string region="cn")
        { _salt = salt ?? ""; _http = http ?? DefaultHttp; _region=region=="os"?"os":"cn"; }
        private MiyousheRegionProfile Profile => MiyousheCatalog.Regions[_region];

        private static HttpClient CreateHttp()
        {
            var handler = new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        }

        /// <summary>t40：device 由调用方传入（按账号持久化，见 CredentialStore.GetOrCreateDeviceIdAsync）。</summary>
        internal async Task<(string Ticket,string Url)> CreateQrAsync(CancellationToken ct, string? device = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Profile.PassportCreate) { Content = new ByteArrayContent(Array.Empty<byte>()) };
            // ★ t37：x-rpc-app_id 由 AddCommon 统一添加（此前这里重复加两遍 → 服务端 -3005）
            // ★ t40：device_id 不再每次 NewGuid（风控特征），由持久化层提供
            AddCommon(request, device ?? Guid.NewGuid().ToString("D"));
            var reply = await SendAsync(request, ct).ConfigureAwait(false);
            var data = Data(reply);
            string ticket = String(data,"ticket"), url = String(data,"url");
            if (ticket.Length == 0 || url.Length == 0) throw new InvalidDataException("二维码接口缺少 ticket/url");
            return (ticket,url);
        }

        internal async Task<(string Status,MiyousheCredential? Credential)> PollQrAsync(string ticket, string account, CancellationToken ct)
        {
            var prior = await MiyousheCredentialStore.LoadAsync(account, _region, ct).ConfigureAwait(false)
                ?? new MiyousheCredential { DeviceId = await MiyousheCredentialStore.GetOrCreateDeviceIdAsync(account, ct).ConfigureAwait(false) };
            string body = JsonSerializer.Serialize(new { ticket });
            using var request = new HttpRequestMessage(HttpMethod.Post, Profile.PassportQuery) { Content = JsonContent(body) };
            // ★ t37：x-rpc-app_id 由 AddCommon 统一添加（原此处用硬编码 bll8iq97cem8，改为 Profile.AppId 一处收口）
            AddCommon(request, prior.DeviceId);
            var reply = await SendAsync(request, ct).ConfigureAwait(false);
            var data = Data(reply); string status = String(data,"status");
            if (!status.Equals("Confirmed",StringComparison.OrdinalIgnoreCase)) return (status,null);
            status = "Confirmed";
            var cookies = ParseCookies(reply);
            var credential = new MiyousheCredential
            {
                LToken = Get(cookies,Profile.LTokenName), LtUid = Get(cookies,Profile.LtUidName),
                LtMid = Get(cookies,"ltmid_v2"), CookieToken = Get(cookies,Profile.CookieTokenName),
                AccountId = Get(cookies,Profile.AccountIdName), AccountMid = Get(cookies,"account_mid_v2"), SToken = Get(cookies,Profile.StokenName),
                StUid = Get(cookies,"stuid"), Mid = Get(cookies,"mid"), Region=_region,
                DeviceId = prior.DeviceId, LastOkAt = DateTimeOffset.Now
            };
            if (data.TryGetProperty("user_info",out var user))
            { credential.Aid = String(user,"aid"); if (credential.Mid.Length == 0) credential.Mid = String(user,"mid"); }
            if (credential.SToken.Length == 0) credential.SToken = Get(cookies,"stoken");
            if (credential.StUid.Length == 0) credential.StUid = Get(cookies,"stuid_v2");
            if (credential.AccountId.Length == 0) credential.AccountId = credential.LtUid;
            if (credential.CookieToken.Length == 0 || credential.AccountId.Length == 0)
                throw new InvalidDataException("扫码确认响应缺少必要凭据");
            await MiyousheCredentialStore.SaveAsync(account,_region,credential,ct).ConfigureAwait(false);
            return (status,credential);
        }

        internal async Task<List<MiyousheRole>> GetRolesAsync(string account, MiyousheCredential credential, CancellationToken ct)
        {
            string query = "game_biz=" + (_region == "os" ? "hk4e_global" : "hk4e_cn");
            using var request = new HttpRequestMessage(HttpMethod.Get,Profile.ApiBase + "/binding/api/getUserGameRolesByCookie?" + query);
            AddAuthorized(request,credential,query,null);
            var reply = await SendAsync(request,ct).ConfigureAwait(false);
            var data = Data(reply);
            if (!data.TryGetProperty("list",out var list) || list.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("绑定角色列表格式无效");
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var roles = new List<MiyousheRole>();
            var facts = new List<(MiyousheRole Role, string Raw)>();
            foreach (var item in list.EnumerateArray())
            {
                string uid = String(item,"game_uid");
                var role = new MiyousheRole(account,uid,String(item,"region"),String(item,"nickname"),Int(item,"level") ?? 0);
                if (uid.Length == 0 || role.Region.Length == 0 || role.Region.StartsWith("os_", StringComparison.OrdinalIgnoreCase) != (_region == "os"))
                    throw new InvalidDataException("角色缺少 UID 或区服与登录区域不符");
                roles.Add(role);
                facts.Add((role, item.GetRawText()));
            }
            if (!await MiyousheStore.Shared.ReplaceRoleListAsync(account, _region, facts, now, ct).ConfigureAwait(false))
                throw new IOException("角色列表保存失败");
            return roles;
        }
        internal async Task<(bool IsSign,string Raw)> GetSignInfoAsync(MiyousheCredential credential, MiyousheRole role, CancellationToken ct)
        {
            var game = MiyousheCatalog.Games[_region == "os" ? "hk4e_global@os" : "hk4e_cn@cn"];
            string query = Query(new[]{("act_id",game.ActId),("uid",role.GameUid),("region",role.Region)});
            string endpoint = _region == "os" ? game.EndpointBase + "/info" : SignInfoUrl;
            if (_region == "os") query += "&lang=zh-cn";
            using var request = new HttpRequestMessage(HttpMethod.Get,endpoint+"?"+query);
            AddAuthorized(request,credential,query,null);
            var reply = await SendAsync(request,ct).ConfigureAwait(false);
            var data = Data(reply);
            return (Bool(data,"is_sign") == true,data.GetRawText());
        }

        internal async Task<object> ReadSignCalendarAsync(string account, MiyousheCredential credential,
            MiyousheRole role, CancellationToken ct)
        {
            var game = MiyousheCatalog.Games[_region == "os" ? "hk4e_global@os" : "hk4e_cn@cn"];
            string query = Query(new[]{("act_id",game.ActId),("lang","zh-cn")});
            string home = _region == "os" ? game.EndpointBase + "/home" : "https://api-takumi.mihoyo.com/event/luna/hk4e/home";
            using var req = new HttpRequestMessage(HttpMethod.Get, home + "?" + query);
            if (_region == "cn") req.Headers.TryAddWithoutValidation("x-rpc-signgame", "hk4e");
            var awards = Data(await SendAsync(req,ct).ConfigureAwait(false));
            var (_, raw) = await GetSignInfoAsync(credential, role, ct).ConfigureAwait(false);
            using var info = JsonDocument.Parse(raw);
            var status = info.RootElement;
            if (!DateOnly.TryParseExact(String(status,"today"), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date))
                date = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).Date);
            if (!awards.TryGetProperty("awards", out var list) || list.ValueKind != JsonValueKind.Array ||
                Int(awards,"month") != date.Month || list.GetArrayLength() == 0)
                throw new InvalidDataException("官方奖励列表与当前签到月份不匹配，请刷新");
            string month = date.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var dates = await MiyousheStore.Shared.RunAsync(db => {
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT sign_date FROM my_sign_log WHERE account=$a AND game_uid=$u
                    AND sign_date >= $lo AND sign_date < $hi AND state IN ('success','already') ORDER BY sign_date";
                cmd.Parameters.AddWithValue("$a", account);
                cmd.Parameters.AddWithValue("$u", role.GameUid);
                cmd.Parameters.AddWithValue("$lo", month + "-01");
                cmd.Parameters.AddWithValue("$hi", date.AddMonths(1).ToString("yyyy-MM", CultureInfo.InvariantCulture) + "-01");
                using var r = cmd.ExecuteReader();
                var result = new List<string>();
                while (r.Read()) result.Add(r.GetString(0));
                return result;
            }, new List<string>(), ct).ConfigureAwait(false);
            return new { ok = true, month, today = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                signedDays = Int(status,"total_sign_day"), isSignedToday = Bool(status,"is_sign"), signedDates = dates,
                rewards = list.EnumerateArray().Take(31).Select(item => new { name = String(item,"name"),
                    icon = String(item,"icon"), count = Int(item,"cnt") }).ToArray() };
        }

        internal async Task<MiyousheSignResult> SignAsync(string account, MiyousheCredential credential, MiyousheRole role,
            string date, CancellationToken ct)
        {
            var game = MiyousheCatalog.Games[_region == "os" ? "hk4e_global@os" : "hk4e_cn@cn"];
            string body = _region == "os" ? JsonSerializer.Serialize(new { act_id = game.ActId })
                : JsonSerializer.Serialize(new { act_id = game.ActId, region = role.Region, uid = role.GameUid });
            string endpoint = _region == "os" ? game.EndpointBase + "/sign?lang=zh-cn" : SignUrl;
            using var request = new HttpRequestMessage(HttpMethod.Post,endpoint) { Content = JsonContent(body) };
            AddAuthorized(request,credential,null,body);
            try
            {
                var reply = await SendAsync(request,ct).ConfigureAwait(false);
                var data = Data(reply);
                string reward = "", count = "";
                if (data.TryGetProperty("award",out var award)) { reward = String(award,"name"); count = String(award,"cnt"); }
                return new(account,role.GameUid,date,"success",0,"签到成功",reward,int.TryParse(count,out var n)?n:0,NowMs());
            }
            catch (MiyousheRequestException ex) when (ex.Retcode == -5003)
            { return new(account,role.GameUid,date,"already",-5003,"今日已签到","",0,NowMs()); }
        }

        internal async Task<bool> PullLedgerMonthInfoAsync(string account, MiyousheCredential credential,
            MiyousheRole role, DateTime requestedMonth, DateTime? diaryDay, CancellationToken ct,
            DateTimeOffset? fetchedAtOverride = null)
        {
            int month = requestedMonth.Month;
            string ym = requestedMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var requestedAt = fetchedAtOverride ?? DateTimeOffset.Now;
            using var request = LedgerRequest(credential, role, month);
            var reply = await SendAsync(request,ct).ConfigureAwait(false);
            var fetchedAt = fetchedAtOverride ?? DateTimeOffset.Now;
            var data = Data(reply);
            ValidateLedgerScope(data, role, month);
            var sent = requestedAt.ToOffset(TimeSpan.FromHours(8)).DateTime;
            var received = fetchedAt.ToOffset(TimeSpan.FromHours(8)).DateTime;
            var receivedMonth = new DateTime(received.Year, received.Month, 1);
            var monthStart = new DateTime(requestedMonth.Year, month, 1);
            var oldestMonth = receivedMonth.AddMonths(1 - MiyousheStore.LedgerAvailableMonths);
            // Requests carry a month number without a year. Do not attribute a response crossing the
            // official month boundary, or one outside the official window, to the caller's year.
            if (sent.Year != received.Year || sent.Month != received.Month || monthStart > receivedMonth ||
                monthStart < oldestMonth) return false;
            if (data.TryGetProperty("month_data",out var m) && m.ValueKind == JsonValueKind.Object)
            {
                // The oldest selectable month can carry placeholder comparison fields for its unavailable predecessor.
                bool hasPreviousMonth = monthStart > oldestMonth;
                int saved = await MiyousheStore.Shared.SaveLedgerMonthAsync(new(account,role.GameUid,ym,
                    Long(m,"current_primogems"),Long(m,"current_mora"),
                    hasPreviousMonth ? Long(m,"last_primogems") : null, hasPreviousMonth ? Long(m,"last_mora") : null,
                    Int(m,"primogem_rate"),Int(m,"mora_rate"),m.GetRawText(),"ys_ledger/monthInfo",fetchedAt.ToUnixTimeMilliseconds()),ct).ConfigureAwait(false);
                if (saved < 0) throw new IOException("札记月汇总写入失败");
            }
            if (sent.Date != received.Date) return false;
            if (diaryDay is not DateTime snapshotDay || received.Year != requestedMonth.Year || received.Month != month ||
                !data.TryGetProperty("day_data", out var dayData) || dayData.ValueKind != JsonValueKind.Object)
                return false;

            var snapshots = new List<MiyousheLedgerDay>(2);
            void AddSnapshot(DateTime date, string prefix)
            {
                long? mora = Long(dayData, prefix + "_mora"), gems = Long(dayData, prefix + "_primogems");
                if (mora.HasValue || gems.HasValue)
                    snapshots.Add(new(account, role.GameUid, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        0, gems, mora, dayData.GetRawText(), "ys_ledger/monthInfo", fetchedAt.ToUnixTimeMilliseconds()));
            }
            AddSnapshot(received.Date, "current");
            AddSnapshot(received.Date.AddDays(-1), "last");
            if (snapshots.Count == 0) return false;
            var savedDay = await MiyousheStore.Shared.SaveLedgerFactsAsync(Array.Empty<MiyousheLedgerEntry>(), snapshots, ct).ConfigureAwait(false);
            if (savedDay < 0) throw new IOException("札记日汇总写入失败");
            return snapshots.Any(s => s.Day == snapshotDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) && s.Mora.HasValue);
        }

        internal async Task PullLedgerAsync(string account, MiyousheCredential credential, MiyousheRole role,
            DateTime requestedMonth, DateTime? diaryDay, Func<int,int,CancellationToken,Task> progress,
            CancellationToken ct, DateTime? detailsSince = null, Action? onDailySummarySaved = null,
            bool skipMonthInfo = false, DateTimeOffset? fetchedAtOverride = null, DateTime? detailsUntil = null)
        {
            if (!skipMonthInfo &&
                await PullLedgerMonthInfoAsync(account, credential, role, requestedMonth, diaryDay, ct, fetchedAtOverride)
                    .ConfigureAwait(false))
                onDailySummarySaved?.Invoke();
            string ym = requestedMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            int allPages=0,allInserted=0;
            for (int kind = 1; kind <= 2; kind++)
            {
                await PullDetailPagesAsync(account,credential,role,ym,requestedMonth,kind,async (pages,inserted,token) =>
                {
                    if (kind==1) { allPages=pages; allInserted=inserted; }
                    await progress(allPages+(kind==2?pages:0),allInserted+(kind==2?inserted:0),token).ConfigureAwait(false);
                },ct, detailsSince, detailsUntil).ConfigureAwait(false);
                if (kind == 1) await DelayBetweenRequestsAsync(ct).ConfigureAwait(false);
            }
        }

        internal void ConfigureTestDelay(int milliseconds) { _pageDelayMs=milliseconds; }

        private sealed record DetailPage(JsonElement Items, int? Number, string Fingerprint)
        {
            internal bool Matches(int page) => Items.GetArrayLength() > 0 && (!Number.HasValue || Number.Value == page);
        }
        private sealed record DetailCursorState(string[] Fingerprints, long BoundaryMs);

        private async Task PullDetailPagesAsync(string account, MiyousheCredential credential, MiyousheRole role,
            string ym, DateTime month, int kind, Func<int,int,CancellationToken,Task> progress, CancellationToken ct,
            DateTime? since, DateTime? until)
        {
            DateTimeOffset monthStart = new(month.Year, month.Month, 1, 0, 0, 0, TimeSpan.FromHours(8));
            DateTimeOffset monthEnd = monthStart.AddMonths(1);
            var from = since is DateTime start ? new DateTimeOffset(start) : monthStart;
            var to = (until ?? since?.AddDays(1)) is DateTime end ? new DateTimeOffset(end) : monthEnd;
            if (from < monthStart) from = monthStart;
            if (to > monthEnd) to = monthEnd;
            if (from >= to) return;
            var scope = new MiyousheLedgerScope(account, role.GameUid, role.Region, ym, kind,
                from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds());

            var saved = await MiyousheStore.Shared.LoadLedgerCursorAsync(scope, ct).ConfigureAwait(false);
            if (await PullDetailPassAsync(credential, role, month, scope, progress, ct, saved).ConfigureAwait(false)) return;
            await DelayBetweenRequestsAsync(ct).ConfigureAwait(false);
            if (!await PullDetailPassAsync(credential, role, month, scope, progress, ct, null).ConfigureAwait(false))
                throw new InvalidDataException("米游社流水分页在读取期间发生变化，请稍后重试");
        }

        private async Task<bool> PullDetailPassAsync(MiyousheCredential credential, MiyousheRole role, DateTime month,
            MiyousheLedgerScope scope, Func<int,int,CancellationToken,Task> progress, CancellationToken ct,
            MiyousheLedgerCursor? cursor)
        {
            const int maxPagesPerPass = 512;
            var store = MiyousheStore.Shared;
            var fingerprints = new List<string>();
            var seenPages = new HashSet<string>(StringComparer.Ordinal);
            long? boundary = null;
            int firstPage = 1;
            var head = await ReadDetailPageAsync(credential, role, month, scope.Kind, 1, ct).ConfigureAwait(false);
            if (cursor != null)
            {
                var state = ReadDetailCursor(cursor, maxPagesPerPass);
                if (state != null && head.Matches(1) && head.Fingerprint == state.Fingerprints[0])
                {
                    var tail = cursor.Page == 1 ? head :
                        await RetryDetailPageAsync(credential, role, month, scope.Kind, cursor.Page, ct).ConfigureAwait(false);
                    if (tail.Matches(cursor.Page) && tail.Fingerprint == state.Fingerprints[^1])
                    {
                        boundary = state.BoundaryMs;
                        firstPage = cursor.Page + 1;
                        fingerprints.AddRange(state.Fingerprints);
                        seenPages.UnionWith(fingerprints);
                        await progress(cursor.Page, 0, ct).ConfigureAwait(false);
                        await DelayBetweenRequestsAsync(ct).ConfigureAwait(false);
                    }
                }
                if (firstPage == 1)
                {
                    EnsureDetailCommit(await store.ClearLedgerStageAsync(cursor, ct).ConfigureAwait(false));
                    cursor = null;
                }
            }

            string generation = cursor?.Generation ?? Guid.NewGuid().ToString("N");
            bool reachedCutoff = boundary < scope.WindowStartMs;
            int terminalPage = reachedCutoff ? firstPage - 1 : firstPage;
            for (int page = firstPage; !reachedCutoff; page++)
            {
                var response = page == 1 ? head :
                    await ReadDetailPageAsync(credential, role, month, scope.Kind, page, ct).ConfigureAwait(false);
                terminalPage = page;
                if (response.Items.GetArrayLength() == 0 && (response.Number is null or 0 || response.Number == page))
                    break;
                if (!response.Matches(page) || !seenPages.Add(response.Fingerprint) ||
                    !TryAdvanceBoundary(response.Items, month.Year, ref boundary))
                    return await DiscardChangedStageAsync(store, cursor, ct).ConfigureAwait(false);

                fingerprints.Add(response.Fingerprint);
                cursor = new(scope, page, JsonSerializer.Serialize(new DetailCursorState(fingerprints.ToArray(), boundary!.Value)),
                    generation);
                EnsureDetailCommit(await store.StageLedgerPageAsync(cursor, new(response.Items.GetRawText(), NowMs()), ct)
                    .ConfigureAwait(false));
                await progress(page, 0, ct).ConfigureAwait(false);
                reachedCutoff = boundary < scope.WindowStartMs;
                if (reachedCutoff) break;
                if (page - firstPage + 1 == maxPagesPerPass)
                    throw new InvalidDataException("米游社流水达到分页上限，尚未读完整");
                await DelayBetweenRequestsAsync(ct).ConfigureAwait(false);
            }
            if (cursor == null)
            {
                await progress(terminalPage, 0, ct).ConfigureAwait(false);
                return true;
            }

            // Changing offsets can look sorted at a same-second boundary. Recheck the first page before publishing.
            var checkedHead = await RetryDetailPageAsync(credential, role, month, scope.Kind, 1, ct).ConfigureAwait(false);
            if (!checkedHead.Matches(1) || checkedHead.Fingerprint != fingerprints[0])
                return await DiscardChangedStageAsync(store, cursor, ct).ConfigureAwait(false);
            var pages = await store.ReadLedgerStageAsync(cursor, ct).ConfigureAwait(false);
            if (pages == null) return await DiscardChangedStageAsync(store, cursor, ct).ConfigureAwait(false);
            var entries = ReadLedgerSnapshot(scope, month.Year, pages);
            bool reconcile = await store.LedgerSnapshotWouldReconcileAsync(scope, entries, ct).ConfigureAwait(false)
                ?? throw new IOException("米游社流水复核失败");
            if (reconcile)
            {
                for (int page = 2; page <= terminalPage; page++)
                {
                    var verified = await RetryDetailPageAsync(credential, role, month, scope.Kind, page, ct).ConfigureAwait(false);
                    bool same = page <= fingerprints.Count
                        ? verified.Matches(page) && verified.Fingerprint == fingerprints[page - 1]
                        : verified.Items.GetArrayLength() == 0 && (verified.Number is null or 0 || verified.Number == page);
                    if (!same) return await DiscardChangedStageAsync(store, cursor, ct).ConfigureAwait(false);
                }
                // Keep the second traversal independently bounded by a stable head as well.
                var finalHead = await RetryDetailPageAsync(credential, role, month, scope.Kind, 1, ct).ConfigureAwait(false);
                if (!finalHead.Matches(1) || finalHead.Fingerprint != fingerprints[0])
                    return await DiscardChangedStageAsync(store, cursor, ct).ConfigureAwait(false);
            }

            var chinaOffset = TimeSpan.FromHours(8);
            var start = DateTimeOffset.FromUnixTimeMilliseconds(scope.WindowStartMs).ToOffset(chinaOffset);
            var end = DateTimeOffset.FromUnixTimeMilliseconds(scope.WindowEndMs).ToOffset(chinaOffset);
            var days = entries.Where(row => row.Num.HasValue)
                .GroupBy(row => DateTimeOffset.FromUnixTimeMilliseconds(row.TsMs!.Value).ToOffset(chinaOffset).Date)
                .Where(group => group.Key >= start.DateTime && group.Key.AddDays(1) <= end.DateTime)
                .Select(group =>
                {
                    long sum = group.Sum(row => row.Num!.Value);
                    return new MiyousheLedgerDay(scope.Account, scope.GameUid, group.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), scope.Kind,
                        scope.Kind == 1 ? sum : null, scope.Kind == 2 ? sum : null,
                        JsonSerializer.Serialize(new { sum }), "ys_ledger/monthDetail", NowMs());
                }).ToArray();
            int inserted = await store.CommitLedgerSnapshotAsync(cursor, entries, days, reconcile, ct).ConfigureAwait(false);
            EnsureDetailCommit(inserted);
            await progress(terminalPage, inserted, ct).ConfigureAwait(false);
            return true;
        }

        private async Task<DetailPage> RetryDetailPageAsync(MiyousheCredential credential, MiyousheRole role,
            DateTime month, int kind, int page, CancellationToken ct)
        {
            await DelayBetweenRequestsAsync(ct).ConfigureAwait(false);
            return await ReadDetailPageAsync(credential, role, month, kind, page, ct).ConfigureAwait(false);
        }

        private static bool TryAdvanceBoundary(JsonElement items, int year, ref long? boundary)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || ParseLedgerTime(String(item, "time"), year) is not DateTimeOffset time)
                    return false;
                long next = time.ToUnixTimeMilliseconds();
                if (boundary < next) return false;
                boundary = next;
            }
            return true;
        }

        private static List<MiyousheLedgerEntry> ReadLedgerSnapshot(MiyousheLedgerScope scope, int year,
            IReadOnlyList<MiyousheLedgerPage> pages)
        {
            var entries = new List<MiyousheLedgerEntry>();
            foreach (var page in pages)
            {
                using var json = JsonDocument.Parse(page.RawList);
                foreach (var item in json.RootElement.EnumerateArray())
                {
                    string time = String(item, "time");
                    long at = ParseLedgerTime(time, year)?.ToUnixTimeMilliseconds()
                        ?? throw new InvalidDataException("米游社流水时间无效");
                    if (at < scope.WindowStartMs || at >= scope.WindowEndMs) continue;
                    entries.Add(new(scope.Account, scope.GameUid, scope.Region, scope.YearMonth, scope.Kind,
                        Int(item, "action_id") ?? 0, String(item, "action"), Long(item, "num"),
                        Long(item, "single_morale") ?? Long(item, "single_mora"), Int(item, "count"),
                        time, at, item.GetRawText(), "ys_ledger/monthDetail", page.FetchedAtMs));
                }
            }
            return entries;
        }

        private static async Task<bool> DiscardChangedStageAsync(MiyousheStore store,
            MiyousheLedgerCursor? cursor, CancellationToken ct)
        {
            if (cursor != null) EnsureDetailCommit(await store.ClearLedgerStageAsync(cursor, ct).ConfigureAwait(false));
            return false;
        }


        private async Task<DetailPage> ReadDetailPageAsync(MiyousheCredential credential, MiyousheRole role,
            DateTime month, int kind, int page, CancellationToken ct)
        {
            using var request = LedgerRequest(credential, role, month.Month, kind, page);
            var data = Data(await SendAsync(request, ct).ConfigureAwait(false));
            ValidateLedgerScope(data, role, month.Month);
            if (!data.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("米游社流水分页格式无效");
            string fingerprint = MiyousheStore.CanonicalLedgerHash(list);
            return new(list, Int(data, "page") ?? Int(data, "current_page"), fingerprint);
        }

        private static DetailCursorState? ReadDetailCursor(MiyousheLedgerCursor saved, int maxPagesPerPass)
        {
            if (saved.Generation.Length == 0 || saved.Page < 1 || saved.Page > int.MaxValue - maxPagesPerPass - 1)
                return null;
            try
            {
                var state = JsonSerializer.Deserialize<DetailCursorState>(saved.StateJson);
                return state?.Fingerprints?.Length == saved.Page ? state : null;
            }
            catch (JsonException) { return null; }
        }


        private static void EnsureDetailCommit(int result)
        {
            if (result < 0 || !MiyousheStore.Shared.IsHealthy) throw new IOException("米游社流水写入失败");
        }
        private async Task<MiyousheReply> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            ct = timeout.Token;
            using var response = await _http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
            if ((int)response.StatusCode is 429 or 403)
                throw new MiyousheRequestException((int)response.StatusCode,"请求受限，请稍后重试或在官方 App 验证");
            string text;
            try
            {
                await response.Content.LoadIntoBufferAsync(4_000_000, ct).ConfigureAwait(false);
                text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (HttpRequestException) { throw new IOException("米游社响应不可读或超过大小限制"); }
            if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                throw new MiyousheRequestException(-10001,"登录已失效，请重新登录");
            if (!response.IsSuccessStatusCode)
                throw new IOException("米游社接口暂不可用（HTTP "+(int)response.StatusCode+"）");
            try
            {
                using var doc = JsonDocument.Parse(text);
                int code = Int(doc.RootElement,"retcode") ?? throw new InvalidDataException("米游社响应缺少状态码");
                if (code != 0) throw new MiyousheRequestException(code,SafeServerMessage(String(doc.RootElement,"message"),code));
                if (!doc.RootElement.TryGetProperty("data",out var data))
                    throw new InvalidDataException("米游社响应缺少 data");
                CheckVerification(data);
                var cookies = response.Headers.TryGetValues("Set-Cookie",out var values) ? values.ToArray() : Array.Empty<string>();
                return new MiyousheReply(code,"",data.Clone(),cookies);
            }
            catch (JsonException) { throw new InvalidDataException("米游社响应格式无效"); }
        }

        private static JsonElement Data(MiyousheReply response) => response.Data;

        private HttpRequestMessage LedgerRequest(MiyousheCredential credential, MiyousheRole role, int month, int? kind = null, int page = 1)
        {
            bool overseas = _region == "os";
            var parameters = new List<(string, string)> {
                (overseas ? "uid" : "bind_uid", role.GameUid), (overseas ? "region" : "bind_region", role.Region),
                ("month", month.ToString(CultureInfo.InvariantCulture)) };
            if (overseas) parameters.Add(("lang", "zh-cn"));
            if (kind.HasValue)
            {
                parameters.Add(("type", kind.Value.ToString(CultureInfo.InvariantCulture)));
                parameters.Add((overseas ? "current_page" : "page", page.ToString(CultureInfo.InvariantCulture)));
                parameters.Add((overseas ? "page_size" : "limit", "20"));
            }
            string url = overseas ? Profile.LedgerBase + (kind.HasValue ? "/month_detail" : "/month_info")
                : kind.HasValue ? MonthDetailUrl : MonthInfoUrl;
            string query = Query(parameters);
            var request = new HttpRequestMessage(HttpMethod.Get, url + "?" + query);
            AddAuthorized(request, credential, query, null);
            return request;
        }

        private static void ValidateLedgerScope(JsonElement data, MiyousheRole role, int month)
        {
            string uid = String(data, "uid"), region = String(data, "region");
            if ((uid.Length != 0 && uid != role.GameUid) || (region.Length != 0 && region != role.Region)
                || (Int(data, "data_month") is int returnedMonth && returnedMonth != month))
                throw new InvalidDataException("札记返回的角色、区服或月份与请求不一致");
        }

        /// <summary>
        /// 公共请求头。★ t37：x-rpc-app_id **统一在此处添加一次**（此前 CreateQrAsync 加了两遍
        /// 导致服务端 -3005「参数不合法」、PollQrAsync 用硬编码 bll8iq97cem8 又加一遍——
        /// 三处收拢成一处，任何路径（含 AddAuthorized→AddCommon）都只会发一个）。
        /// </summary>
        private void AddCommon(HttpRequestMessage request, string device)
        {
            request.Headers.TryAddWithoutValidation("User-Agent","Mozilla/5.0 (Windows NT 10.0; Win64; x64) SoulLink/3.3");
            request.Headers.TryAddWithoutValidation("Accept","application/json, text/plain, */*");
            request.Headers.TryAddWithoutValidation("x-rpc-device_id",device);
            request.Headers.TryAddWithoutValidation("x-rpc-client_type","4");
            request.Headers.TryAddWithoutValidation("x-rpc-app_version","2.70.1");
            request.Headers.TryAddWithoutValidation("x-rpc-app_id", Profile.AppId);
            request.Headers.TryAddWithoutValidation("Referer",Profile.Referer);
        }

        private void AddAuthorized(HttpRequestMessage request, MiyousheCredential credential, string? query, string? body)
        {
            if (credential.Region != _region) throw new InvalidOperationException("登录区域与请求区域不一致");
            AddCommon(request,credential.DeviceId);
            request.Headers.Remove("Referer"); request.Headers.TryAddWithoutValidation("Referer",Profile.Referer);
            request.Headers.TryAddWithoutValidation("Cookie",CookieHeader(credential));
            request.Headers.TryAddWithoutValidation("x-rpc-signgame","hk4e");
            if (_salt.Length == 0 && _region != "os")
                throw new InvalidOperationException("米游社 DS salt 为空：请到设置页填写 MiyousheDsSalt（国服 x4 salt），然后重试。");
            // 国际服参考实现只要求 Referer/Cookie，未证实的 x4 salt 不伪造；配置后可显式覆盖发送。
            if (_salt.Length > 0)
                request.Headers.TryAddWithoutValidation("DS",CreateDs(_salt,body,query));
        }

        internal static string CreateDs(string salt, string? body, string? query, long? unixSeconds = null, string? random = null)
        {
            string t = (unixSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString();
            string r = random ?? RandomNumberGenerator.GetInt32(100000,1000000).ToString();
            string q = "";
            if (!string.IsNullOrEmpty(query))
                q = string.Join("&",query.Split('&').Select(p => p.Split('=',2)).OrderBy(p => p[0],StringComparer.Ordinal)
                    .Select(p => p[0]+"="+(p.Length>1?p[1]:"")));
            string raw = "salt="+salt+"&t="+t+"&r="+r+"&b="+(body??"")+"&q="+q;
            return t+","+r+","+Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
        }

        /// <summary>
        /// 组装请求用 Cookie 头。
        ///
        /// ★★ 旧键名优先（导入来源的真实情况）★★
        ///   从 BetterGI 导入的凭据可能使用旧键名
        ///   （ltoken / ltuid / cookie_token / account_id / mid），
        ///   而 cn 档案的结构化字段名是 v2。把 v1 的值挂在 v2 名下，服务端会判为无效，
        ///   所以只要 <see cref="MiyousheCredential.RawCookie"/> 非空就**原样回放**，
        ///   再补上结构化字段里独有的项（例如 stoken_v2 / stuid / aid）。
        ///   扫码登录拿到的凭据没有 RawCookie，走原来的结构化拼装。
        /// </summary>
        internal string CookieHeader(MiyousheCredential c)
        {
            var list = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Put(string name,string value)
            { if (!string.IsNullOrEmpty(value) && seen.Add(name)) list.Add(name+"="+value); }

            bool raw = !string.IsNullOrEmpty(c.RawCookie);
            if (raw)
                foreach (string part in c.RawCookie.Split(';'))
                {
                    string item = part.Trim(); if (item.Length == 0) continue;
                    int eq = item.IndexOf('=');
                    if (eq <= 0) continue;
                    Put(item[..eq].Trim(), item[(eq+1)..].Trim());
                }
            if (raw && _region == "os") return string.Join("; ", list);

            // 原文已带旧键名（ltoken/ltuid/cookie_token/account_id/mid）时，
            // **绝不**再把同一批值挂到 v2 名下 —— 那正是「服务端判无效」的根因。
            // 原文缺失的项（例如 stoken_v2 / stuid / aid）才用结构化字段补。
            if (!raw || !HasRaw(c, "ltoken_v2", "ltoken")) Put(Profile.LTokenName, c.LToken);
            if (!raw || !HasRaw(c, "ltuid_v2", "ltuid")) Put(Profile.LtUidName, c.LtUid);
            if (!raw || !HasRaw(c, "cookie_token_v2", "cookie_token")) Put(Profile.CookieTokenName, c.CookieToken);
            if (!raw || !HasRaw(c, "account_id_v2", "account_id", "ltuid_v2", "ltuid")) Put(Profile.AccountIdName, c.AccountId);
            if (!raw && _region == "cn")
                Put("account_mid_v2", !string.IsNullOrEmpty(c.AccountMid) ? c.AccountMid :
                    !string.IsNullOrEmpty(c.Mid) ? c.Mid : c.LtMid);
            if (!raw || !HasRaw(c, "ltmid_v2", "mid")) Put("ltmid_v2", c.LtMid);
            if (!raw || !HasRaw(c, "stoken_v2", "stoken")) Put(Profile.StokenName, c.SToken);
            Put("stuid", c.StUid);
            Put("mid", c.Mid);
            return string.Join("; ",list);
        }

        /// <summary>原文里是否已有这些键之一（忽略大小写）。</summary>
        private static bool HasRaw(MiyousheCredential c, params string[] names)
        {
            foreach (string part in c.RawCookie.Split(';'))
            {
                string item = part.Trim(); if (item.Length == 0) continue;
                int eq = item.IndexOf('=');
                if (eq <= 0) continue;
                string key = item[..eq].Trim();
                foreach (string name in names)
                    if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static Dictionary<string,string> ParseCookies(MiyousheReply reply)
        {
            var result = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in reply.Cookies)
            {
                string pair = line.Split(';',2)[0]; int split = pair.IndexOf('=');
                if (split > 0) result[pair[..split].Trim()] = pair[(split+1)..].Trim();
            }
            return result;
        }
        internal static string CreateQrPng(string url)
        {
            using var generator = new QRCoder.QRCodeGenerator();
            using var data = generator.CreateQrCode(url,QRCoder.QRCodeGenerator.ECCLevel.M);
            using var qr = new QRCoder.PngByteQRCode(data);
            // ★ t42 复查：真实米游社 URL 约 132 字符 → QR 57 模块。GetGraphic(8) 无静默区
            //   → 456px 图片顶满 460 窗口被裁、且缺二维码规范要求的 4 模块白边。
            //   改 GetGraphic(6, drawQuietZones:true)：57×6=342px + 4×2×6=48px 静默区 = 390px，
            //   带静默区、尺寸匹配窗口、6px/模块在高 DPI（150%/200%）下仍清晰可扫。
            return Convert.ToBase64String(qr.GetGraphic(6, drawQuietZones: true));
        }

        private static StringContent JsonContent(string json) => new(json,Encoding.UTF8,"application/json");
        private static string Query(IEnumerable<(string Key,string Value)> values)
            => string.Join("&",values.Select(v => Uri.EscapeDataString(v.Key)+"="+Uri.EscapeDataString(v.Value)));
        private static string Get(Dictionary<string,string> cookies,string name) => cookies.TryGetValue(name,out var value) ? value : "";
        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private static Task DelayBetweenRequestsAsync(CancellationToken ct)
            => Task.Delay(TimeSpan.FromMilliseconds(_pageDelayMs == 2000 ? RandomNumberGenerator.GetInt32(2000,5001) : _pageDelayMs),ct);

        internal static void CheckVerification(JsonElement data)
        {
            static bool Flag(JsonElement item, string key) => String(item, key) is "true" or "1";
            if (data.ValueKind != JsonValueKind.Object) return;
            if (Flag(data, "is_risk") || Flag(data, "risk") || Flag(data, "gt_result") ||
                (data.TryGetProperty("gt_result", out var gt) && gt.ValueKind == JsonValueKind.Object &&
                 (Flag(gt, "is_risk") || Flag(gt, "risk") || String(gt, "challenge").Length != 0)))
                throw new MiyousheRequestException(1034, "请求需要验证，请在官方 App 核对");
        }

        private static string String(JsonElement element,string name)
        {
            if (!element.TryGetProperty(name,out var value)) return "";
            return value.ValueKind switch
            {
                JsonValueKind.String => value.GetString() ?? "",
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "true", JsonValueKind.False => "false", _ => ""
            };
        }
        internal static long? Long(JsonElement element,string name)
            => long.TryParse(String(element,name),System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,out var value) ? value : null;
        private static int? Int(JsonElement element,string name)
            => int.TryParse(String(element,name),System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture,out var value) ? value : null;
        private static bool? Bool(JsonElement element,string name)
        {
            if (!element.TryGetProperty(name,out var value)) return null;
            if (value.ValueKind == JsonValueKind.True) return true;
            if (value.ValueKind == JsonValueKind.False) return false;
            return String(element,name) == "1";
        }
        private static readonly Regex LedgerTimePattern = new(
            @"^(?<year>\d{4}[-/])?\d{1,2}[-/]\d{1,2}[T\s]+\d{1,2}:\d{2}(?::\d{2}(?:\.\d+)?)?\s*(?<offset>[zZ]|[+-]\d\d:?\d\d)?$",
            RegexOptions.CultureInvariant);

        internal static DateTimeOffset? ParseLedgerTime(string value, int? year)
        {
            value = value.Trim();
            var match = LedgerTimePattern.Match(value);
            if (!match.Success) return null;
            if (!match.Groups["year"].Success)
            {
                if (!year.HasValue) return null;
                value = year.Value.ToString("0000", CultureInfo.InvariantCulture) + "-" + value.Replace('/', '-');
            }
            if (match.Groups["offset"].Success)
                return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var explicitTime) ? explicitTime : null;
            return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wallTime)
                ? new DateTimeOffset(DateTime.SpecifyKind(wallTime, DateTimeKind.Unspecified), TimeSpan.FromHours(8)) : null;
        }
        private static string SafeServerMessage(string message,int code)
        {
            if (code == -5003) return "今日已签到";
            if (MiyousheRequestException.IsLoginError(code)) return "当前登录凭据已失效，请重新登录";
            if (code is 1034 or 10035 or 5003 or 10041) return "触发服务端风控，请人工处理并重新扫码";
            // 不回显可能包含票据/URL 的服务端文本，只保留有限长度的通用失败描述。
            return "米游社请求失败（retcode="+code+"）";
        }
    }
}
