using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopSeat;

namespace SoulLink.Plugins.CoopDogfood;

internal sealed partial class CoopRoomSettingsApi
{
    private sealed record Reply(string State, int Count, string? Team, string[]? Members, int Passed, bool NeedKazuha,
        int Capacity, string[]? Hosts, int Round, string? Host, PotRoom? Room, PotRoom[]? Rooms, PotRoom? PublicRoom,
        Ride[]? Rides, int? Generation, int SkipRoutes, int? RouteVersion);

    internal async Task<PotRoom[]> RoomsAsync(object payload, CancellationToken ct)
    {
        var session = SoulLink.Services.RemoteLink.CoopOwnerSession ?? throw new InvalidOperationException();
        var result = await SendPotAsync(session, payload, ct);
        return result switch
        {
            { State: "rooms", Rooms: { } rooms, PublicRoom: { } hall } => [hall, .. rooms],
            { State: "created", Room: { } room } => [room],
            { State: "closed" } => [],
            _ => throw new InvalidDataException()
        };
    }

    private async Task<Reply> SendPotAsync(object session, object payload, CancellationToken ct)
    {
        RequireCurrentSession(session);
        using var request = Request(session, RoomPath + "/pots", HttpMethod.Post);
        request.Content = JsonContent.Create(payload);
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        RequireCurrentSession(session);
        if (!response.IsSuccessStatusCode)
        {
            string? code = null;
            try
            {
                using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
                if (body.RootElement.ValueKind == JsonValueKind.Object &&
                    body.RootElement.TryGetProperty("error", out var reason) && reason.ValueKind == JsonValueKind.String)
                    code = reason.GetString();
            }
            catch (JsonException) { /* Proxies may return plain text or an empty body. */ }
            throw PotFailure(response.StatusCode, code);
        }
        var result = await response.Content.ReadFromJsonAsync<Reply>(ct).ConfigureAwait(false);
        RequireCurrentSession(session);
        return result ?? throw new InvalidDataException();
    }

    private const string UserMessage = "SoulLink.GameAutomation.UserMessage";
    internal static HttpRequestException PotFailure(HttpStatusCode status, string? code)
    {
        // Only known service codes may be displayed or written to the application log.
        string? reason = code switch
        {
            "coop_maintenance" => "维护期间已禁止联机，请等待管理员解除。",
            "invalid_version" => "联机服务尚未支持当前盗罐匹配版本。",
            "invalid_operation" => "联机服务尚未支持当前盗罐操作。",
            "invalid_routes" => "请在角色配置中核对出战角色，并至少选择一条 07 至 10 路线。",
            "room_routes_changed" => "房间路线已变化，请刷新房间。",
            "seat_busy" => "该角色已有在线席位，请先下线或等待席位释放。",
            "room_invite_required" or "invalid_invite" => "请核对房间邀请和受邀 UID。",
            "role_unavailable" => "该角色当前不可参与匹配，请检查角色状态。",
            "room_exists" => "已创建同类房间，请刷新房间。",
            "invalid_roster" => "请检查房间人数和成员 UID。",
            "invalid_round" or "invalid_generation" => "轮次或重组进度已变化，请刷新房间后重新上线。",
            "round_incomplete" => "本轮仍有集合点未完成，请核对队伍进度和执行器版本。",
            "pot_ride_capacity" => "当前发车队伍已满，请稍后再试。",
            "pot_entry_not_found" => "未找到本车记录，请刷新房间后重新上线。",
            _ => null
        };
        string message = reason ?? status switch
        {
            HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed => "当前联机服务未提供盗罐接口，请联系管理员确认服务版本。",
            HttpStatusCode.BadRequest => "服务未接受盗罐请求，请核对角色配置与匹配版本。",
            HttpStatusCode.Unauthorized => "登录已失效，请重新登录 SoulLink。",
            HttpStatusCode.Forbidden => "请核对账号权限与房间邀请。",
            HttpStatusCode.Conflict => "席位或房间状态已变化，请刷新房间。",
            HttpStatusCode.TooManyRequests => "请求过于频繁，请稍后再试。",
            _ => "盗罐服务暂时不可用，请稍后再试。"
        };
        var error = new HttpRequestException(message, null, status);
        error.Data[UserMessage] = $"{message}（HTTP {(int)status}）";
        if (reason != null) error.Data["PotCode"] = code;
        return error;
    }

    internal static string PotDiagnostic(Exception error)
        => $"{error.Data["PotStep"] ?? "request"} · " +
            (error is HttpRequestException { StatusCode: { } status }
                ? $"HTTP {(int)status}" + (error.Data["PotCode"] is string code ? $" · {code}" : "")
                : error.GetType().Name);

    internal async Task MatchAsync(object session, string account, Job job, PotRoom? room, string? invite,
        RunMatchedV1 execute, Func<CancellationToken, Task<IDisposable>> dispatch, Func<bool> current,
        Action<string> progress, CancellationToken ct)
    {
        const int version = 2;
        string id = Guid.NewGuid().ToString("N");
        int size = room?.Capacity ?? 4;
        bool completed = false, release = true;
        string operation = "join";
        bool retried = false, recording = false;
        int activeRound = 0, generation = 0, saved = 0;
        string? incident = null;
        var pickups = new System.Collections.Generic.Dictionary<string, int>();
        async Task<Reply> Record(string reason, CancellationToken token)
        {
            var items = pickups.Select(pair => new { name = pair.Key, count = pair.Value }).ToArray();
            var reply = await SendPotAsync(session, new { version, op = "report", id, round = activeRound,
                generation, reason, items }, token).ConfigureAwait(false);
            return reply.State == "reported" ? reply : throw new InvalidDataException();
        }
        async Task<Reply> Send(object body, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!current()) throw new OperationCanceledException();
            var reply = await SendPotAsync(session, body, token).ConfigureAwait(false);
            if (!current()) throw new OperationCanceledException();
            if (reply.State == "aborted")
            {
                // The ride has already ended. Don't blame each remaining seat for
                // the original failure or send another leave.
                release = false;
                var error = new InvalidDataException();
                error.Data[UserMessage] = activeRound == 0
                    ? "匹配席位已释放，请刷新房间后重新上线。"
                    : $"第 {activeRound} 轮已中止，请在发车记录查看终止原因和席位。";
                throw error;
            }
            return reply;
        }
        async Task<bool> ReportFailure(Exception error)
        {
            if (!recording || activeRound == 0 || !release || error.Data["PotCode"] is "coop_maintenance")
                return false;
            string failure = ct.IsCancellationRequested ? "cancelled" : incident ??
                (error is TimeoutException or TaskCanceledException ? "timeout" :
                    error is HttpRequestException ? "network" : "execution");
            if (failure is "login-repeat" or "login-failed")
                error.Data[UserMessage] = failure == "login-repeat" ? "再次异地登录，已放弃本车。" : "重登未能恢复原账号，已放弃本车。";
            using var limit = new CancellationTokenSource(3000);
            // A failure report is scoped to a generation. A bare leave isn't.
            // If the response is lost, let the lease expire instead of cancelling
            // a replacement generation started by another player.
            release = failure == "cancelled";
            try
            {
                var reply = await Record(failure, limit.Token);
                return reply.Generation > generation && !ct.IsCancellationRequested && current();
            }
            catch (Exception) { /* Keep the original failure. */ }
            return false;
        }
        var poll = new { version, op = "poll", id };
        // Only a status read is safe to repeat. Keep the retry within the existing lease.
        async Task<Reply> Poll(CancellationToken token)
        {
            try { return await Send(poll, token).ConfigureAwait(false); }
            catch (Exception e) when (!token.IsCancellationRequested && current() &&
                e is TimeoutException or TaskCanceledException or HttpRequestException
                    { StatusCode: null or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout })
            {
                await Task.Delay(600, token).ConfigureAwait(false);
                return await Send(poll, token).ConfigureAwait(false);
            }
        }
        try
        {
            // An unconfigured avatar must not force a character change in the worker.
            bool negotiate = job.PotRoutesV2;
            Task<Reply> Join() => Send(new { version, op = negotiate ? "join-v3" : "join", id, uid = job.Self,
                avatar = job.Avatar.Length == 0 ? "未知角色" : job.Avatar, job.Routes,
                room = room?.Id ?? "", invite }, ct);
            Reply result;
            try { result = await Join(); }
            catch (HttpRequestException error) when (negotiate && error.StatusCode == HttpStatusCode.BadRequest &&
                error.Data["PotCode"] is "invalid_operation")
            {
                // Only an explicit rejection proves that the first join did not take a seat.
                negotiate = false;
                progress("匹配暂不支持 SL 路线，本车使用旧版路线。");
                result = await Join();
            }
            operation = "poll";
            while (result.State == "waiting" && result.Capacity == size && result.Count >= 1 && result.Count <= size)
            {
                progress($"已上线，等待盗罐队员就绪（{result.Count}/{size}）。" +
                    (result.NeedKazuha ? "还需要一名枫原万叶。" : ""));
                await Task.Delay(2000, ct);
                result = await Poll(ct);
            }
            if (result.Members is not { } members || !Guid.TryParseExact(result.Team, "N", out _) ||
                result.Hosts is not { Length: > 0 } hosts || !hosts.SequenceEqual(room?.Hosts ?? members) ||
                members.Length != size || room != null && !members.SequenceEqual(room.Roster))
                throw new InvalidDataException();
            string team = result.Team!;
            int? planVersion = result.RouteVersion;
            if (negotiate ? planVersion is not (2 or 3) : planVersion is not (null or 2))
                throw new InvalidDataException("未确认联机路线版本。");
            bool sl = planVersion == 3;
            if (negotiate) progress(sl ? "全员已确认 SL 路线。" : "队伍中有旧版成员，本车统一使用旧版路线。");
            for (int round = 1; round <= hosts.Length; round++)
            {
                if (activeRound != round)
                {
                    activeRound = round;
                    pickups.Clear();
                    saved = 0;
                    generation = 0;
                }
                string host = hosts[round - 1];
                bool regroup = false;
                void Validate(Reply reply)
                {
                    // A legacy seat can see the optional v2 acknowledgement
                    // appear mid-ride. A negotiated plan must never change.
                    bool wrongPlan = negotiate ? reply.RouteVersion != planVersion : reply.RouteVersion is not (null or 2);
                    if (reply.State != "matched" || wrongPlan || reply.Team != team || reply.Count != size || reply.Round != round ||
                        reply.Host != host || reply.Members == null || !members.SequenceEqual(reply.Members) ||
                        reply.Hosts == null || !hosts.SequenceEqual(reply.Hosts))
                    {
                        // Never send a failure report or a leave for an assignment
                        // whose identity no longer matches our verified team.
                        release = false;
                        throw new InvalidDataException();
                    }
                }
                Validate(result);
                recording = result.Generation.HasValue;
                generation = result.Generation ?? 0;
                if (result.Passed != 0 || generation < 0 || generation > size ||
                    result.SkipRoutes < 0 || result.SkipRoutes >= job.Routes.Length ||
                    generation == 0 && result.SkipRoutes != 0) throw new InvalidDataException();
                var assignment = job with { PotRoutesV2 = sl, Members = [host, .. members.Where(m => m != host)], Host = host,
                    Routes = job.Routes[result.SkipRoutes..], RideEvents = recording, ReloginUsed = recording && retried };
                if (!PotRoutes.ValidJob(assignment)) throw new InvalidDataException();
                string prefix = $"第 {round}/{hosts.Length} 轮 · 房主 {host} · ";
                progress(prefix + "正在准备本轮");
                int step = 0, route = result.SkipRoutes;
                PotSyncPlan? plan = null;
                using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
                bool recovering = false;
                void Progress(string message)
                {
                    if (recording && message.StartsWith("ride:", StringComparison.Ordinal))
                    {
                        if (message.StartsWith("ride:item:", StringComparison.Ordinal))
                        {
                            string name = message[10..];
                            if (name is "冒险家" or "幸运儿" or "游医" or "教官" or "战狂" or "流放者")
                                pickups[name] = Math.Min(1000, (pickups.TryGetValue(name, out int n) ? n : 0) + 1);
                        }
                        else if (message == "ride:login-start")
                        {
                            if (retried) throw new InvalidDataException();
                            Volatile.Write(ref recovering, true);
                            // Allow the worker's two-minute login, UID check and report.
                            life.CancelAfter(TimeSpan.FromMinutes(3));
                            retried = true;
                            incident = "login-failed";
                            progress(prefix + "检测到异地登录，尝试重新登录一次");
                        }
                        else if (message == "ride:login-repeat") incident = "login-repeat";
                        return;
                    }
                    progress(prefix + Describe(message));
                }
                void CheckGeneration(Reply reply)
                {
                    if ((reply.Generation ?? 0) == generation) return;
                    if (reply.Generation > generation)
                    {
                        Volatile.Write(ref regroup, true);
                        life.Cancel();
                        throw new OperationCanceledException(life.Token);
                    }
                    throw new InvalidDataException();
                }
                void CheckProgress(Reply reply, bool heartbeat = false)
                {
                    Validate(reply);
                    // Another seat can finish login first. Renew this seat while
                    // the worker verifies the original UID. It cannot meet any
                    // new barriers until it has reported its own recovery.
                    if (heartbeat && Volatile.Read(ref recovering) && reply.Generation > generation)
                    {
                        if (reply.Generation > size || reply.Passed != 0 ||
                            reply.SkipRoutes < result.SkipRoutes || reply.SkipRoutes >= job.Routes.Length)
                            throw new InvalidDataException();
                        return;
                    }
                    CheckGeneration(reply);
                }
                async Task Meet(string point, CancellationToken token)
                {
                    if (recording && point == "ride:recovered" && incident == "login-failed")
                    {
                        // The worker only emits this after verifying the UID. A lost
                        // report response may now be reconciled by polling.
                        incident = null;
                        Reply resumed;
                        try { resumed = await Record("login-retry", token); }
                        finally
                        {
                            life.CancelAfter(Timeout.InfiniteTimeSpan);
                            Volatile.Write(ref recovering, false);
                        }
                        if (resumed.Generation > generation) Volatile.Write(ref regroup, true);
                        else if (route != job.Routes.Length) throw new InvalidDataException();
                        return;
                    }
                    if (Volatile.Read(ref recovering)) throw new InvalidDataException();
                    if (recording && saved != pickups.Values.Sum())
                    {
                        try
                        {
                            var snapshot = await Record("", token);
                            saved = pickups.Values.Sum();
                            CheckGeneration(snapshot);
                        }
                        catch (HttpRequestException) { /* retry the cumulative snapshot at the next barrier */ }
                        catch (TaskCanceledException) when (!token.IsCancellationRequested) { /* report timed out */ }
                    }
                    if (step < 2)
                    {
                        if (point != (step == 0 ? "ready" : "party")) throw new InvalidDataException();
                        await Arrive(point, token);
                        return;
                    }
                    if (route >= job.Routes.Length) throw new InvalidDataException();
                    plan ??= new PotSyncPlan(job.Routes[route], sl);
                    string[] arrivals;
                    try { arrivals = plan.Accept(point); }
                    catch (InvalidDataException error)
                    {
                        error.Data[UserMessage] = prefix + job.Routes[route] + " 线集合点顺序异常，请核对路线与执行器版本。";
                        throw;
                    }
                    foreach (string arrival in arrivals) await Arrive(arrival, token);
                    if (point.EndsWith("/end", StringComparison.Ordinal))
                    {
                        ++route;
                        plan = null;
                    }
                }
                async Task Arrive(string point, CancellationToken token)
                {
                    ++step;
                    var reply = await Send(new { version, op = "meet", id, round, point, step, generation }, token).ConfigureAwait(false);
                    CheckProgress(reply);
                    int polls = 0;
                    while (reply.Passed == step - 1)
                    {
                        await Task.Delay(++polls <= 2 ? 450 : 1150, token).ConfigureAwait(false);
                        reply = await Poll(token).ConfigureAwait(false);
                        CheckProgress(reply);
                    }
                    if (reply.Passed != step) throw new InvalidDataException();
                }
                async Task KeepAlive()
                {
                    try
                    {
                        while (true)
                        {
                            await Task.Delay(9000, life.Token).ConfigureAwait(false);
                            CheckProgress(await Poll(life.Token).ConfigureAwait(false), heartbeat: true);
                        }
                    }
                    catch (OperationCanceledException) when (life.IsCancellationRequested) { }
                    catch { life.Cancel(); throw; }
                }
                try
                {
                    var heartbeat = KeepAlive();
                    try
                    {
                        operation = "execute";
                        await execute(account, JsonSerializer.Serialize(assignment), Progress,
                            dispatch, () => current() && ReferenceEquals(session, SoulLink.Services.RemoteLink.CoopOwnerSession), Meet, life.Token);
                        if (!Volatile.Read(ref regroup) && route != job.Routes.Length) throw new InvalidDataException();
                    }
                    finally
                    {
                        life.Cancel();
                        await heartbeat;
                    }
                }
                catch (Exception error) when (!ct.IsCancellationRequested && current() && recording && release &&
                    !Volatile.Read(ref recovering) && incident != "login-repeat")
                {
                    // A worker can fail while another member is rejoining, before
                    // our next heartbeat observes the generation change.
                    if (!Volatile.Read(ref regroup))
                    {
                        bool changed = false;
                        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        probe.CancelAfter(3000);
                        try
                        {
                            var latest = await Send(poll, probe.Token);
                            Validate(latest);
                            changed = latest.Generation > generation;
                        }
                        catch (Exception e) when (!ct.IsCancellationRequested &&
                            e is HttpRequestException or TimeoutException or TaskCanceledException)
                        {
                            // Keep the worker's error if this optional status read fails.
                        }
                        if (!changed && !await ReportFailure(error)) throw;
                        Volatile.Write(ref regroup, true);
                    }
                }
                if (Volatile.Read(ref regroup))
                {
                    incident = null;
                    result = await Poll(ct);
                    Validate(result);
                    if (!(result.Generation > generation) || result.SkipRoutes < route) throw new InvalidDataException();
                    release = true;
                    progress(prefix + "队员重新登录，重新组队并继续未完成路线");
                    round--;
                    continue;
                }
                if (recording && saved != pickups.Values.Sum()) await Record("", ct);
                progress(prefix + "等待全员回到单人世界");
                operation = "done";
                result = await Send(new { version, op = "done", id, round, generation }, ct);
                while (result.State == "matched" && result.Round == round)
                {
                    Validate(result);
                    await Task.Delay(850, ct);
                    result = await Poll(ct);
                }
            }
            completed = result.State == "done" && result.Team == team && result.Round == hosts.Length;
            if (!completed) throw new InvalidDataException();
        }
        catch (Exception error)
        {
            await ReportFailure(error);
            error.Data["PotStep"] = operation;
            if (operation == "join" && error is HttpRequestException { StatusCode: { } status } && (int)status is >= 400 and < 500)
                release = false;
            if (error is HttpRequestException && error.Data[UserMessage] == null)
                error.Data[UserMessage] = "无法连接盗罐服务，请检查登录与网络。";
            error.Data[UserMessage] ??= error switch
            {
                TimeoutException or TaskCanceledException => "等待队员或联机服务响应超时，请核对网络和同车进度。",
                InvalidDataException => "盗罐队伍或轮次校验失败，请刷新房间后重新上线。",
                OperationCanceledException => "账号授权或会话状态已变化，已停止本次任务。",
                _ => "盗罐执行中断，请检查本会话的执行器日志。"
            };
            progress(ct.IsCancellationRequested ? "已停止" : error.Data[UserMessage] as string ?? "匹配或执行中断，已停止。");
            throw;
        }
        finally
        {
            if (!completed && release)
            {
                using var timeout = new CancellationTokenSource(3000);
                try { await SendPotAsync(session, new { version, op = "leave", id }, timeout.Token); }
                catch (Exception) { /* The server lease also ends disconnected runs. */ }
            }
        }
    }

    private static string Describe(string message) => message switch
    {
        "ready" => "等待队员就绪", "party" => "等待组队确认",
        _ when message.Contains("/fight_") => message[..2] + " 线 · 等待全员到点",
        _ when message.Contains("/loot_") => message[..2] + " 线 · 等待全员拾取",
        _ when message.Contains("/tp_") => message[..2] + " 线 · 等待全员传送",
        _ when message.EndsWith("/end", StringComparison.Ordinal) => message[..2] + " 线 · 等待全员结束",
        _ => message
    };
}
