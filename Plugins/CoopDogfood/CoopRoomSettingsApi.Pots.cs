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
        int Capacity, string[]? Hosts, int Round, string? Host, PotRoom? Room, PotRoom[]? Rooms, PotRoom? PublicRoom);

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
            "invalid_version" => "联机服务尚未支持当前盗罐匹配版本。",
            "invalid_routes" => "请在角色配置中检查出战角色和路线，不能只选 99。",
            "room_routes_changed" => "房间路线已变化，请刷新房间。",
            "seat_busy" => "该角色已有在线席位，请先下线或等待席位释放。",
            "room_invite_required" or "invalid_invite" => "请核对房间邀请和受邀 UID。",
            "role_unavailable" => "该角色当前不可参与匹配，请检查角色状态。",
            "room_exists" => "已创建同类房间，请刷新房间。",
            "invalid_roster" => "请检查房间人数和成员 UID。",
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
        async Task<Reply> Send(object body, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!current()) throw new OperationCanceledException();
            var reply = await SendPotAsync(session, body, token).ConfigureAwait(false);
            if (!current()) throw new OperationCanceledException();
            return reply;
        }
        var poll = new { version, op = "poll", id };
        try
        {
            var result = await Send(new { version, op = "join", id, uid = job.Self, job.Avatar, job.Routes,
                room = room?.Id ?? "", invite }, ct);
            operation = "poll";
            while (result.State == "waiting" && result.Capacity == size && result.Count >= 1 && result.Count <= size)
            {
                progress($"等待盗罐队员 {result.Count}/{size}" + (result.NeedKazuha ? " · 还需万叶" : ""));
                await Task.Delay(2000, ct);
                result = await Send(poll, ct);
            }
            if (result.Members is not { } members || !Guid.TryParseExact(result.Team, "N", out _) ||
                result.Hosts is not { Length: > 0 } hosts || !hosts.SequenceEqual(room?.Hosts ?? members) ||
                members.Length != size || room != null && !members.SequenceEqual(room.Roster))
                throw new InvalidDataException();
            string team = result.Team!;
            for (int round = 1; round <= hosts.Length; round++)
            {
                string host = hosts[round - 1];
                void Validate(Reply reply)
                {
                    if (reply.State != "matched" || reply.Team != team || reply.Count != size || reply.Round != round ||
                        reply.Host != host || reply.Members == null || !members.SequenceEqual(reply.Members) ||
                        reply.Hosts == null || !hosts.SequenceEqual(reply.Hosts)) throw new InvalidDataException();
                }
                Validate(result);
                if (result.Passed != 0) throw new InvalidDataException();
                var assignment = job with { Members = [host, .. members.Where(m => m != host)], Host = host };
                if (!PotRoutes.ValidJob(assignment)) throw new InvalidDataException();
                string prefix = $"第 {round}/{hosts.Length} 轮 · 房主 {host} · ";
                progress(prefix + "正在准备队伍");
                int step = 0, route = 0;
                using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
                async Task Meet(string point, CancellationToken token)
                {
                    if (step switch
                        {
                            0 => point != "ready",
                            1 => point != "party",
                            _ => route >= job.Routes.Length || !point.StartsWith(job.Routes[route] + "/", StringComparison.Ordinal)
                        }) throw new InvalidDataException();
                    ++step;
                    var reply = await Send(new { version, op = "meet", id, round, point, step }, token).ConfigureAwait(false);
                    Validate(reply);
                    int polls = 0;
                    while (reply.Passed == step - 1)
                    {
                        await Task.Delay(++polls <= 2 ? 450 : 1150, token).ConfigureAwait(false);
                        reply = await Send(poll, token).ConfigureAwait(false);
                        Validate(reply);
                    }
                    if (reply.Passed != step) throw new InvalidDataException();
                    if (point.EndsWith("/end", StringComparison.Ordinal)) ++route;
                }
                async Task KeepAlive()
                {
                    try
                    {
                        while (true)
                        {
                            await Task.Delay(9000, life.Token).ConfigureAwait(false);
                            Validate(await Send(poll, life.Token).ConfigureAwait(false));
                        }
                    }
                    catch (OperationCanceledException) when (life.IsCancellationRequested) { }
                    catch { life.Cancel(); throw; }
                }
                var heartbeat = KeepAlive();
                try
                {
                    operation = "execute";
                    await execute(account, JsonSerializer.Serialize(assignment), message => progress(prefix + Describe(message)),
                        dispatch, () => current() && ReferenceEquals(session, SoulLink.Services.RemoteLink.CoopOwnerSession), Meet, life.Token);
                    if (route != job.Routes.Length) throw new InvalidDataException();
                }
                finally
                {
                    life.Cancel();
                    await heartbeat;
                }
                progress(prefix + "等待全员回到单人世界");
                operation = "done";
                result = await Send(new { version, op = "done", id, round }, ct);
                while (result.State == "matched" && result.Round == round)
                {
                    Validate(result);
                    await Task.Delay(850, ct);
                    result = await Send(poll, ct);
                }
            }
            completed = result.State == "done" && result.Team == team && result.Round == hosts.Length;
            if (!completed) throw new InvalidDataException();
        }
        catch (Exception error)
        {
            error.Data["PotStep"] = operation;
            if (operation == "join" && error is HttpRequestException { StatusCode: { } status } && (int)status is >= 400 and < 500)
                release = false;
            if (error is HttpRequestException && error.Data[UserMessage] == null)
                error.Data[UserMessage] = "无法连接盗罐服务，请检查登录与网络。";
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
        "ready" => "等待队员切队", "party" => "等待组队确认",
        _ when message.Contains("/fight_") => message[..2] + " 线 · 等待全员到点",
        _ when message.Contains("/loot_") => message[..2] + " 线 · 等待全员拾取",
        _ when message.Contains("/tp_") => message[..2] + " 线 · 等待全员传送",
        _ when message.EndsWith("/end", StringComparison.Ordinal) => message[..2] + " 线 · 等待全员结束",
        _ => message
    };
}
