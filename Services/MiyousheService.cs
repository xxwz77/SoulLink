using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services
{
    public sealed record MiyoushePullStatus(string BatchId, string Account, string GameUid, string State,
        string Detail, int Pages, int Inserted, long StartedAtMs, long UpdatedAtMs);

    /// <summary>扫码会话、单账号串行任务、失效退避与结果持久化。</summary>
    internal static class MiyousheService
    {
        private sealed class QrState { internal string Account=""; internal string Ticket=""; internal string Region="cn"; internal DateTime Expires; }
        private static readonly ConcurrentDictionary<string,QrState> QrSessions = new();
        private static readonly ConcurrentDictionary<string,MiyoushePullStatus> PullStatuses = new();
        private static readonly ConcurrentDictionary<(string Account, string Region),long> PausedUntilTick = new();
        private static readonly SemaphoreSlim NetworkGate = new(1,1);
        internal static event Action<string, string>? LedgerRefreshed;
        private static int _running;
        internal static int Running => Volatile.Read(ref _running);

        internal static Func<string,MiyousheClient>? ClientFactoryForTest;
        internal static Func<string,string,MiyousheClient>? RegionClientFactoryForTest;
        internal static Func<int,Task>? DelayForTest;
        internal static Func<DateTime>? LedgerNowForTest;
        internal static string EffectiveDsSalt(AppSettings? settings, string region)
            => region == "os"
                ? settings?.MiyousheOsDsSalt ?? ""
                : string.IsNullOrWhiteSpace(settings?.MiyousheDsSalt)
                    ? AppSettings.DefaultMiyousheDsSalt
                    : settings!.MiyousheDsSalt.Trim();

        internal static MiyousheClient Client(string? salt = null, string region="cn")
        {
            string configured = EffectiveDsSalt(App.Config?.Settings, region);
            return RegionClientFactoryForTest?.Invoke(salt ?? configured,region) ?? ClientFactoryForTest?.Invoke(salt ?? configured) ?? new(salt ?? configured, null, region);
        }

        internal static Task<MiyousheQrSession> BeginQrAsync(string account,CancellationToken ct) => BeginQrAsync(account,"cn",ct);
        internal static async Task<MiyousheQrSession> BeginQrAsync(string account,string region,CancellationToken ct)
        {
            RequireAccount(account);
            if (region != "cn") throw new InvalidOperationException("国际服请在米游社页面选择 HoYoLAB 网页登录");
            // ★ t40：按账号取持久化 device_id（老账号沿用凭据值；新账号生成一次落盘），
            //   不再每次 NewGuid（风控特征：服务端视角=每秒一台新设备）
            string device = await MiyousheCredentialStore.GetOrCreateDeviceIdAsync(account, ct).ConfigureAwait(false);
            var pair = await Client(null,region).CreateQrAsync(ct, device).ConfigureAwait(false);
            string id = Guid.NewGuid().ToString("N");
            QrSessions[id] = new QrState { Account=account,Region=region,Ticket=pair.Ticket,Expires=DateTime.UtcNow.AddMinutes(5) };
            return new(id,account,"Created",MiyousheClient.CreateQrPng(pair.Url),
                "请用米游社 App 扫码，并在手机端确认；二维码约 5 分钟有效");
        }

        internal static void CancelQr(string id) => QrSessions.TryRemove(id, out _);

        internal static async Task<MiyousheQrSession> PollQrAsync(string id,CancellationToken ct)
        {
            if (!QrSessions.TryGetValue(id,out var state)) throw new InvalidOperationException("二维码会话不存在，请重新生成");
            if (state.Expires < DateTime.UtcNow) { QrSessions.TryRemove(id,out _); throw new InvalidOperationException("二维码已过期，请重新生成"); }
            try
            {
                var result = await Client(null,state.Region).PollQrAsync(state.Ticket,state.Account,ct).ConfigureAwait(false);
                if (result.Credential != null)
                {
                    QrSessions.TryRemove(id,out _);
                    SelectLoginRegion(state.Account, "cn");
                    await MiyousheStore.Shared.SetCredentialStateAsync(state.Account,"ok","扫码确认成功，凭据已加密保存",NowMs(),ct,"cn").ConfigureAwait(false);
                    return new(id,state.Account,"Confirmed","", "扫码成功，凭据已加密保存",
                        result.Credential.AccountId,MiyousheCredentialStore.Mask(result.Credential.Aid));
                }
                return new(id,state.Account,result.Status,"","等待手机端操作");
            }
            catch (MiyousheRequestException ex) when (ex.Retcode is -3501 or -3505)
            { QrSessions.TryRemove(id,out _); throw new InvalidOperationException(ex.Retcode == -3501 ? "二维码已过期，请重新生成" : "用户已取消扫码"); }
        }

        // Keep the original method signatures used by already-installed desktop modules.
        internal static Task<MiyousheLoginStatus> LoginStatusAsync(string account, CancellationToken ct, string? region = null)
            => LoginStatusAsync(account, ct, region, null);

        internal static async Task<MiyousheLoginStatus> LoginStatusAsync(string account, CancellationToken ct,
            string? region, MiyousheCredential? known)
        {
            region ??= RegionFor(account);
            var status = known == null ? await MiyousheCredentialStore.StatusAsync(account,ct,region).ConfigureAwait(false)
                : MiyousheCredentialStore.Status(account, region, known);
            if (status.State != "stored") return status;
            var lastCheck = await MiyousheStore.Shared.GetCredentialStateAsync(account,ct,region).ConfigureAwait(false);
            return lastCheck is { State: "needs_login" } && lastCheck.UpdatedAtMs >= status.UpdatedAtMs
                ? status with { State = lastCheck.State, Detail = lastCheck.Detail }
                : status;
        }

        /// <summary>读该账号绑定的原神角色（本地库，不联网）。无角色时返回空列表 + 原因。</summary>
        public static async Task<(List<MiyousheRole> Roles, string Reason)> GetRolesForUiAsync(
            string account, CancellationToken ct = default, string? region = null)
        {
            var roles = new List<MiyousheRole>();
            region ??= RegionFor(account);
            try
            {
                roles.AddRange((await MiyousheStore.Shared.QueryRolesAsync(account, ct).ConfigureAwait(false))
                    .Where(role => MatchesRegion(role, region)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            if (roles.Count > 0) return (roles, "");

            string reason;
            try
            {
                var credential = await MiyousheCredentialStore.LoadAsync(account, region, ct).ConfigureAwait(false);
                reason = credential == null
                    ? "需要重新登录米游社"
                    : "已登录，但还没有角色数据（等一次拉取或签到后就有了）";
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { reason = "需要重新登录米游社"; }
            return (roles, reason);
        }

        public static string GetDefaultRole(string account, string? region = null)
        {
            if (App.Config?.Settings is not { } settings) return "";
            string selected = MiyousheSignPreferences.RegionFor(settings, account);
            region ??= selected;
            if (settings.MiyousheRegionalDefaultRoles.TryGetValue(RoleKey(account, region), out var uid))
                return uid;
            return region == selected ? settings.MiyousheDefaultRole.GetValueOrDefault(account, "") : "";
        }

        public static async Task<bool> SetDefaultRoleAsync(string account, string gameUid,
            CancellationToken ct = default, string? region = null)
        {
            if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(gameUid)) return false;
            string targetRegion = region ?? RegionFor(account);
            var (roles, _) = await GetRolesForUiAsync(account, ct, targetRegion).ConfigureAwait(false);
            if (!roles.Any(role => string.Equals(role.GameUid, gameUid, StringComparison.OrdinalIgnoreCase))) return false;
            ct.ThrowIfCancellationRequested();
            return SaveDefaultRole(account, gameUid, targetRegion, requireSelectedRegion: region == null);
        }

        private static readonly object DefaultRoleGate = new();

        internal static async Task BindOverseasAsync(string account, MiyousheCredential credential, CancellationToken ct)
        {
            RequireAccount(account);
            if (credential.Region != "os") throw new InvalidDataException("请使用国际服账号");
            await NetworkGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var roles = await Client(null, "os").GetRolesAsync(account, credential, ct).ConfigureAwait(false);
                await MiyousheCredentialStore.SaveAsync(account, "os", credential, ct).ConfigureAwait(false);
                SelectLoginRegion(account, "os", roles);
                await MiyousheStore.Shared.SetCredentialStateAsync(account,"ok","HoYoLAB 登录已验证",NowMs(),ct,"os").ConfigureAwait(false);
            }
            finally { NetworkGate.Release(); }
        }

        internal static string RegionFor(string account) => App.Config?.Settings is { } settings
            ? MiyousheSignPreferences.RegionFor(settings, account) : "cn";
        internal static string RoleRegion(MiyousheRole role)
            => role.Region.StartsWith("os_", StringComparison.OrdinalIgnoreCase) ? "os" : "cn";

        internal static bool MatchesRegion(MiyousheRole role, string region) => RoleRegion(role) == region;

        internal static bool TryGetQrTarget(string id, out string account, out string region)
        {
            if (QrSessions.TryGetValue(id, out var state))
            {
                account = state.Account;
                region = state.Region;
                return true;
            }
            account = region = "";
            return false;
        }

        private static string RoleKey(string account, string region) => region + ":" + account;

        internal static void SelectLoginRegion(string account, string region, IReadOnlyList<MiyousheRole>? verifiedRoles = null)
        {
            lock (DefaultRoleGate)
            {
                var config = App.Config ?? throw new InvalidOperationException("账号配置不可用");
                var settings = config.Settings;
                string previousRegion = RegionFor(account);
                string previousRole = GetDefaultRole(account, previousRegion);
                string role = GetDefaultRole(account, region);
                if (verifiedRoles != null && !verifiedRoles.Any(item => item.GameUid == role))
                    role = verifiedRoles.Count == 1 ? verifiedRoles[0].GameUid : "";

                settings.MiyousheRegionalDefaultRoles = new(settings.MiyousheRegionalDefaultRoles, StringComparer.OrdinalIgnoreCase)
                {
                    [RoleKey(account, previousRegion)] = previousRole,
                    [RoleKey(account, region)] = role
                };
                settings.MiyousheAccountRegions = new(settings.MiyousheAccountRegions, StringComparer.OrdinalIgnoreCase)
                {
                    [account] = region
                };
                WriteLegacyDefault(settings, account, role);
                PausedUntilTick.TryRemove((account, region), out _);
                ConfigStore.Save(config);
            }
        }

        // Callers validate the UID against the account's stored roles before saving.
        internal static bool SaveDefaultRole(string account, string gameUid, string expectedRegion, bool requireSelectedRegion = true)
        {
            lock (DefaultRoleGate)
            {
                var config = App.Config;
                if (config?.Settings == null || (requireSelectedRegion && RegionFor(account) != expectedRegion)) return false;
                if (string.Equals(GetDefaultRole(account, expectedRegion), gameUid, StringComparison.OrdinalIgnoreCase)) return true;
                config.Settings.MiyousheRegionalDefaultRoles = new(config.Settings.MiyousheRegionalDefaultRoles, StringComparer.OrdinalIgnoreCase)
                {
                    [RoleKey(account, expectedRegion)] = gameUid
                };
                if (RegionFor(account) == expectedRegion) WriteLegacyDefault(config.Settings, account, gameUid);
                ConfigStore.Save(config);
                return true;
            }
        }

        private static void WriteLegacyDefault(AppSettings settings, string account, string gameUid)
        {
            var roles = new Dictionary<string, string>(settings.MiyousheDefaultRole, StringComparer.OrdinalIgnoreCase);
            if (gameUid.Length == 0) roles.Remove(account);
            else roles[account] = gameUid;
            settings.MiyousheDefaultRole = roles;
        }

        internal sealed record WorkResult(bool ok, string? error = null, string? state = null,
            string? account = null, int roles = 0, int signed = 0, int entries = 0, DateTime? retryAfter = null,
            DateTime? summaryAt = null);

        private enum LedgerWork { Full, Summary, Details }

        internal static Task<WorkResult> RunForAccountAsync(string account,bool sign,bool ledger,CancellationToken ct,
            bool retryLogin = false, string? expectedLedgerUid = null, string? region = null)
            => RunForAccountCoreAsync(account, sign, ledger, ct, retryLogin, expectedLedgerUid, LedgerWork.Full, targetRegion: region);

        internal static Task<WorkResult> SignForLoginAsync(string account, string region, string expectedLogin, CancellationToken ct)
            => RunForAccountCoreAsync(account, true, false, ct, false, null, LedgerWork.Full,
                targetRegion: region, expectedLogin: expectedLogin);

        internal static Task<WorkResult> RefreshDailyMoraAsync(string account, string expectedLedgerUid, CancellationToken ct)
            => RunForAccountCoreAsync(account, false, true, ct, false, expectedLedgerUid, LedgerWork.Summary);

        internal static Task<WorkResult> RefreshMoraDetailsAsync(string account, string expectedLedgerUid,
            DateTime summaryAt, CancellationToken ct)
            => RunForAccountCoreAsync(account, false, true, ct, false, expectedLedgerUid, LedgerWork.Details, summaryAt);

        private static async Task<WorkResult> RunForAccountCoreAsync(string account, bool sign, bool ledger,
            CancellationToken ct, bool retryLogin, string? expectedLedgerUid, LedgerWork work, DateTime? priorSummaryAt = null,
            string? targetRegion = null, string? expectedLogin = null)
        {
            bool dailySummaryOnly = work == LedgerWork.Summary;
            RequireAccount(account);
            string region = targetRegion ?? RegionFor(account);
            var credential = await MiyousheCredentialStore.LoadAsync(account,region,ct).ConfigureAwait(false);
            if (expectedLogin != null && credential?.Revision != expectedLogin)
                return new WorkResult(false, "登录已变化，请刷新后重新确认", "cancelled");
            if (credential == null || (ledger && string.IsNullOrWhiteSpace(credential.CookieToken) &&
                string.IsNullOrWhiteSpace(credential.RawCookie)))
                return new WorkResult(false, region == "os" ? "请先在米游社页面登录 HoYoLAB" : "未登录，请先扫码", "needs_login");
            var lastCheck = await MiyousheStore.Shared.GetCredentialStateAsync(account,ct,region).ConfigureAwait(false);
            bool rejected = lastCheck is { State: "needs_login" } && lastCheck.UpdatedAtMs >= credential.UpdatedAt.ToUnixTimeMilliseconds();
            if (rejected && !retryLogin)
                return new WorkResult(false, lastCheck!.Detail, "needs_login");
            if (dailySummaryOnly && string.IsNullOrWhiteSpace(expectedLedgerUid))
                return new WorkResult(false, "请先为此账号设置默认原神角色", "default_role");
            if (!(rejected && retryLogin) && ActivePauseEnd(account, region) is DateTime until)
                return new WorkResult(false, "账号处于退避期，请稍后重试或重新扫码", "failed", retryAfter: until);
            if (expectedLedgerUid != null && GetDefaultRole(account, region) != expectedLedgerUid)
                return new WorkResult(false, "默认角色已更改", "changed");
            if (work == LedgerWork.Details)
                await NetworkGate.WaitAsync(ct).ConfigureAwait(false);
            else if (!await NetworkGate.WaitAsync(0,ct).ConfigureAwait(false))
                return new WorkResult(false, "另一账号任务进行中，请稍后重试", "queued");
            Interlocked.Exchange(ref _running,1);
            bool healthAtStart=MiyousheStore.Shared.IsHealthy;
            try
            {
                if (work == LedgerWork.Details &&
                    ActivePauseEnd(account, region) is DateTime pausedWhileWaiting)
                    return new WorkResult(false, "账号处于退避期，请稍后重试或重新扫码", "failed", retryAfter: pausedWhileWaiting);
                if (targetRegion == null && RegionFor(account) != region) return new WorkResult(false, "账号区服已更改", "changed");
                var client = Client(null, region);
                var cachedRole = work != LedgerWork.Full
                    ? (await MiyousheStore.Shared.QueryRolesAsync(account, ct).ConfigureAwait(false))
                        .FirstOrDefault(role => role.GameUid == expectedLedgerUid && !string.IsNullOrWhiteSpace(role.Region) && MatchesRegion(role, region))
                    : null;
                List<MiyousheRole> roles = cachedRole != null ? [cachedRole]
                    : await client.GetRolesAsync(account,credential,ct).ConfigureAwait(false);
                if (roles.Count == 0) return new WorkResult(false, "米游社账号未绑定原神角色", "skipped");
                string ledgerUid = ledger ? GetDefaultRole(account, region) : "";
                if (expectedLedgerUid != null && ledgerUid != expectedLedgerUid)
                    return new WorkResult(false, "默认角色已更改", "changed");
                string ledgerError = "";
                if (ledger && !roles.Any(r => r.GameUid == ledgerUid && ledgerUid.Length > 0))
                    ledgerError = ledgerUid.Length == 0 ? "请先为此账号设置默认原神角色" : "默认角色已不在该账号的角色列表，请重新选择";
                if (!sign && ledgerError.Length > 0) return new WorkResult(false, ledgerError, "default_role");
                int signed=0, entries=0;
                bool dailySummarySaved = false;
                DateTime? summaryAt = null;
                string? signError = null;
                foreach (var role in roles)
                {
                    if (sign)
                    {
                        string day=DateTime.Now.ToString("yyyy-MM-dd");
                        if (!await MiyousheStore.Shared.HasSignAsync(account,role.GameUid,day,ct).ConfigureAwait(false))
                        {
                            MiyousheSignResult result;
                            try
                            {
                                var (already,_) = await client.GetSignInfoAsync(credential,role,ct).ConfigureAwait(false);
                                result = already
                                    ? new MiyousheSignResult(account,role.GameUid,day,"already",0,"查询到今日已签到","",0,NowMs())
                                    : await client.SignAsync(account,credential,role,day,ct).ConfigureAwait(false);
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                result=SignFailure(account,role.GameUid,day,ex);
                                await HandleFailureAsync(account,region,ex,ct).ConfigureAwait(false);
                            }
                            await MiyousheStore.Shared.SaveSignAsync(result,ct).ConfigureAwait(false);
                            if (result.State is "needs_login" or "risk")
                                return new WorkResult(false, result.State == "risk" ? "请在官方 App 中完成验证" : "登录凭据已失效，请重新登录",
                                    result.State, account, roles.Count, signed, entries);
                            if (result.State is "success" or "already") signed++;
                            else signError ??= result.State;
                        }
                    }
                    if (!sign && role.GameUid != ledgerUid) continue;
                    if (ledger && ledgerError.Length == 0 && role.GameUid == ledgerUid)
                    {
                        var now = LedgerNowForTest?.Invoke() ?? DateTime.Now;
                        if (dailySummaryOnly)
                        {
                            dailySummarySaved = await client.PullLedgerMonthInfoAsync(account, credential, role, LedgerCalendar(now).Date,
                                DogfoodRecordReader.CurrentBusinessDay(now), ct,
                                LedgerNowForTest == null ? null : new DateTimeOffset(now)).ConfigureAwait(false);
                            summaryAt = now;
                            if (GetDefaultRole(account, region) != expectedLedgerUid)
                                return new WorkResult(false, "默认角色已更改", "changed");
                            if (dailySummarySaved) NotifyLedgerRefreshed(account, ledgerUid);
                            break;
                        }
                        try
                        {
                            entries += await PullWithStatusAsync(client, account, credential, role, now, ct, priorSummaryAt)
                                .ConfigureAwait(false);
                        }
                        finally
                        {
                            // Only published receipts are eligible for attribution, including earlier completed months.
                            if (!ct.IsCancellationRequested)
                            {
                                try
                                {
                                    await MoraRouteIncome.UpdateAsync(account, ledgerUid, ct,
                                        LedgerNowForTest == null ? null : new DateTimeOffset(now)).ConfigureAwait(false);
                                    if (MiyousheStore.Shared.IsHealthy) NotifyLedgerRefreshed(account, ledgerUid);
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    App.AppendErrorLog("MoraRouteIncome", ex);
                                }
                            }
                        }
                        if (work == LedgerWork.Details) break;
                    }
                    await DelayAsync(ct).ConfigureAwait(false);
                }
                if (healthAtStart && !MiyousheStore.Shared.IsHealthy) throw new IOException("米游社数据库写入失败");
                if (signError != null)
                    return new WorkResult(false, "部分原神角色未完成签到", signError, account, roles.Count, signed, entries);
                PausedUntilTick.TryRemove((account, region),out _);
                // 查询期间可能已重新登录；这里只记任务状态，避免用旧 Cookie 覆写新凭据。
                await MiyousheStore.Shared.SetCredentialStateAsync(account,"ok","最近请求成功",NowMs(),ct,region).ConfigureAwait(false);
                if (ledgerError.Length > 0) return new WorkResult(false, ledgerError, account: account, signed: signed, entries: entries);
                if (dailySummaryOnly && !dailySummarySaved)
                    return new WorkResult(false, "札记暂未返回今日获得", "summary_unavailable", account, summaryAt: summaryAt);
                return new WorkResult(true, account: account, roles: roles.Count, signed: signed, entries: entries, summaryAt: summaryAt);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var latest = await MiyousheCredentialStore.LoadAsync(account,region,ct).ConfigureAwait(false);
                if ((targetRegion != null || RegionFor(account) == region) && latest?.UpdatedAt == credential.UpdatedAt)
                    await HandleFailureAsync(account,region,ex,ct).ConfigureAwait(false);
                string state = MiyousheRequestException.StateFor(ex);
                return new WorkResult(false, SafeError(ex), state);
            }
            finally { Interlocked.Exchange(ref _running,0); NetworkGate.Release(); }
        }

        private static void NotifyLedgerRefreshed(string account, string gameUid)
        {
            if (LedgerRefreshed is not { } handlers) return;
            foreach (Action<string, string> handler in handlers.GetInvocationList())
            {
                try { handler(account, gameUid); }
                catch (Exception) { LogBus.Warn("摩拉流水更新通知失败"); }
            }
        }

        internal static DateTime[] LedgerMonthsForBusinessDay(DateTime now)
        {
            DateTime current = LedgerCalendar(now);
            DateTime month = new(current.Year, current.Month, 1);
            DateTime earliest = LedgerCalendar(LedgerWindow(now).Start);
            return earliest < month ? [month, month.AddMonths(-1)] : [month];
        }

        private static DateTime LedgerCalendar(DateTime local) => new DateTimeOffset(local).ToOffset(TimeSpan.FromHours(8)).DateTime;

        private static (DateTime Start, DateTime End) LedgerWindow(DateTime now)
        {
            DateTime day = DogfoodRecordReader.CurrentBusinessDay(now);
            DateTime businessStart = day.AddHours(DogfoodRecordReader.DayBoundaryHour);
            DateTime officialStart = new DateTimeOffset(DateTime.SpecifyKind(day, DateTimeKind.Unspecified), TimeSpan.FromHours(8)).LocalDateTime;
            DateTime officialEnd = new DateTimeOffset(DateTime.SpecifyKind(day.AddDays(1), DateTimeKind.Unspecified), TimeSpan.FromHours(8)).LocalDateTime;
            DateTime businessEnd = businessStart.AddDays(1);
            return (officialStart < businessStart ? officialStart : businessStart, officialEnd > businessEnd ? officialEnd : businessEnd);
        }

        internal static IReadOnlyList<MiyoushePullStatus> Statuses() => new List<MiyoushePullStatus>(PullStatuses.Values);
        internal static void ResetTest() { PausedUntilTick.Clear(); PullStatuses.Clear(); ClientFactoryForTest=null; DelayForTest=null; LedgerNowForTest=null; }
        private static async Task<int> PullWithStatusAsync(MiyousheClient client,string account,MiyousheCredential credential,
            MiyousheRole role,DateTime now,CancellationToken ct,DateTime? priorSummaryAt)
        {
            long startedTick = Environment.TickCount64;
            long start=NowMs(); string id=Guid.NewGuid().ToString("N");
            var status=new MiyoushePullStatus(id,account,role.GameUid,"running","逐条流水拉取中",0,0,start,start);
            PullStatuses[account+"\u001f"+role.GameUid]=status;
            await MiyousheStore.Shared.SavePullStatusAsync(status,ct).ConfigureAwait(false);
            MiyousheHost.NoteLedgerAttempt(account, role.GameUid, startedTick);
            try
            {
                DateTime gameDay = DogfoodRecordReader.CurrentBusinessDay(now);
                DateTime calendar = LedgerCalendar(now);
                DateTime currentMonth = new(calendar.Year, calendar.Month, 1);
                DateTimeOffset? fetchedAt = LedgerNowForTest == null ? null : new DateTimeOffset(now);
                bool summaryAlreadyRead = priorSummaryAt is DateTime prior && LedgerCalendar(prior).Date == calendar.Date &&
                    DogfoodRecordReader.CurrentBusinessDay(prior) == gameDay;
                if (!summaryAlreadyRead && await client.PullLedgerMonthInfoAsync(account, credential, role, currentMonth,
                    gameDay, ct, fetchedAt).ConfigureAwait(false))
                    NotifyLedgerRefreshed(account, role.GameUid);
                await PullClosedMonthSummariesAsync(client, account, credential, role, currentMonth, fetchedAt, ct)
                    .ConfigureAwait(false);

                var window = LedgerWindow(now);
                foreach (DateTime month in LedgerMonthsForBusinessDay(now))
                {
                    int previousPages = status.Pages, previousInserted = status.Inserted;
                    await client.PullLedgerAsync(account,credential,role,month,null,async (pages,inserted,token) =>
                    {
                        status=status with { Pages=previousPages+pages,Inserted=previousInserted+inserted,UpdatedAtMs=NowMs() };
                        PullStatuses[account+"\u001f"+role.GameUid]=status;
                        await MiyousheStore.Shared.SavePullStatusAsync(status,token).ConfigureAwait(false);
                    }, ct, detailsSince: window.Start, detailsUntil: window.End, skipMonthInfo: true)
                        .ConfigureAwait(false);
                }
                status=status with { State=status.Inserted>0?"inserted":"completed",Detail=status.Inserted>0?"流水已复核并入库":"流水已复核，无新增记录",UpdatedAtMs=NowMs() };
            }
            catch (Exception ex)
            {
                string detail = ex is MiyousheRequestException request ? request.Message : "拉取中断，保留上次已确认的流水";
                status=status with { State="failed",Detail=detail,UpdatedAtMs=NowMs() };
                PullStatuses[account+"\u001f"+role.GameUid]=status;
                await MiyousheStore.Shared.SavePullStatusAsync(status,CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            PullStatuses[account+"\u001f"+role.GameUid]=status;
            await MiyousheStore.Shared.SavePullStatusAsync(status,ct).ConfigureAwait(false);
            return status.Inserted;
        }

        private static async Task PullClosedMonthSummariesAsync(MiyousheClient client, string account,
            MiyousheCredential credential, MiyousheRole role, DateTime currentMonth, DateTimeOffset? fetchedAt,
            CancellationToken ct)
        {
            var settled = await MiyousheStore.Shared.QuerySettledMonthsAsync(account, role.GameUid, currentMonth, ct)
                .ConfigureAwait(false) ?? throw new IOException("札记月汇总读取失败");
            for (int offset = 1; offset < MiyousheStore.LedgerAvailableMonths; offset++)
            {
                DateTime month = currentMonth.AddMonths(-offset);
                if (settled.Contains(month)) continue;
                await DelayAsync(ct).ConfigureAwait(false);
                try
                {
                    await client.PullLedgerMonthInfoAsync(account, credential, role, month, null, ct, fetchedAt)
                        .ConfigureAwait(false);
                }
                catch (MiyousheRequestException ex) when (!ex.RequiresLogin && !ex.IsRisk) { }
                catch (InvalidDataException) { }
            }
        }

        private static MiyousheSignResult SignFailure(string account,string uid,string day,Exception ex)
        {
            int code=ex is MiyousheRequestException request?request.Retcode:-1;
            string state=MiyousheRequestException.StateFor(ex);
            return new(account,uid,day,state,code,"签到失败；详见账号状态（不记录凭据或请求内容）","",0,NowMs());
        }

        private static async Task HandleFailureAsync(string account,string region,Exception ex,CancellationToken ct)
        {
            string state="failed", detail="网络请求失败，稍后自动重试";
            int minutes=Math.Clamp(App.Config?.Settings?.MiyousheRetryMinutes??60,1,1440);
            if (ex is MiyousheRequestException request)
            {
                if (request.RequiresLogin) { state="needs_login";detail=request.Message; }
                else if (request.IsRisk)
                { state="risk";detail="触发风控，自动任务已暂停，请人工处理";minutes=Math.Max(minutes,1440); }
                else detail="接口返回失败（retcode="+request.Retcode+"）";
            }
            PausedUntilTick[(account, region)] = Environment.TickCount64 + minutes * 60_000L;
            await MiyousheStore.Shared.SetCredentialStateAsync(account,state,detail,NowMs(),ct,region).ConfigureAwait(false);
            // 固定文本：禁止 ex.ToString()/请求 URI/响应头，避免凭据经日志泄漏。
            App.AppendErrorLog("Miyoushe."+state,new InvalidOperationException("米游社任务失败；账号状态已更新，不记录请求或凭据"));
        }

        private static DateTime? ActivePauseEnd(string account, string region)
        {
            if (!PausedUntilTick.TryGetValue((account, region), out long retryAt)) return null;
            long remaining = retryAt - Environment.TickCount64;
            return remaining > 0 ? DateTime.UtcNow.AddMilliseconds(remaining).ToLocalTime() : null;
        }

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private static Task DelayAsync(CancellationToken ct) => DelayForTest?.Invoke(0) ?? Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(2,6)),ct);
        private static void RequireAccount(string account)
        { if (MiyousheCredentialStore.SafeAccount(account).Length==0) throw new ArgumentException("账号名无效"); }
        private static string SafeError(Exception ex)
            => ex is MiyousheRequestException ? ex.Message : "米游社任务失败，请稍后重试或检查配置";
    }
}
