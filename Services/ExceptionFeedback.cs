using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    internal static class ExceptionFeedback
    {
        internal const int MaxDevelopers = 3;
        internal const string CombatStrategyDeveloper = "杂鱼老师";
        internal const string RouteStuckDeveloper = "汐姐姐";
        internal const string CatMentionDeveloper = "喵老湿";
        internal const string TeaBagDeveloper = "老茶袋";
        internal const string SkipInteractionDeveloper = "莫酱";
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
        private static IDisposable? _uploadTick;

        internal sealed record Leader(string Name, long Count);
        internal sealed record Dashboard(bool Ok, string? Message, string? Nickname, Leader[]? Developers, Leader[]? Senders,
            string[]? Roster = null, bool? ManualUsedToday = null);
        private sealed record BatchReceipt(bool Ok, long LastSequence);

        internal static void Initialize()
        {
            if (_uploadTick != null) return;
            RunRecordStore.LiveErrorRecorded += error =>
            {
                string rule = error.AutomaticFeedbackKind.Length == 0 ? error.Kind : error.AutomaticFeedbackKind;
                string? developer = rule switch
                {
                    BgiLogParser.TeaBagErrorFeedbackKind => TeaBagDeveloper,
                    BgiLogParser.CombatStrategyErrorKind => CombatStrategyDeveloper,
                    _ => null,
                };
                if (developer != null) QueueAutomatic(error.RunId + "\n" + error.ContentHash, developer, rule);
            };
            RunRecordStore.LiveFeedbackLogMatched += match =>
            {
                var developer = match.Kind switch
                {
                    BgiLogParser.RouteStuckFeedbackKind => RouteStuckDeveloper,
                    BgiLogParser.CatMentionFeedbackKind => CatMentionDeveloper,
                    BgiLogParser.SkipInteractionFeedbackKind => SkipInteractionDeveloper,
                    _ => null,
                };
                if (developer != null)
                    QueueAutomatic($"{match.Account}\n{match.File}\n{match.TsMs}\n{match.Message}", developer, match.Kind);
            };
            _uploadTick = TickHub.RegisterBackground("异常反馈批量上报", 60, () => _ = SendBatchIfDueAsync());
        }

        internal static void Stop()
        {
            _uploadTick?.Dispose();
            _uploadTick = null;
        }

        private static void QueueAutomatic(string eventKey, string developer, string rule)
        {
            string server = ServerEndpoints.Base;
            if (server.Length == 0 || string.IsNullOrWhiteSpace(App.Config?.Settings?.FeedbackNickname)) return;
            // Keep existing combat event IDs stable through an upgrade.
            if (rule != BgiLogParser.CombatStrategyErrorKind) eventKey = rule + "\n" + eventKey;
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(eventKey));
            RunRecordStore.QueueFeedback(EndpointKey(server), new Guid(bytes.AsSpan(0, 16)), developer, rule,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        private static string EndpointKey(string server) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(server + "\n" + DeviceIdentity.Code)));

        internal static Task<Dashboard> LoadAsync() => GetResultAsync(HttpMethod.Get, "");

        internal static Task<Dashboard> BindAsync(string nickname) =>
            GetResultAsync(HttpMethod.Post, "/profile", new { nickname });

        internal static Task<Dashboard> SubmitManualAsync(Guid eventId, string[] developers) =>
            GetResultAsync(HttpMethod.Post, "/manual", new { eventId, developers });

        internal static void RememberNickname(string? nickname)
        {
            if (string.IsNullOrWhiteSpace(nickname) || !string.IsNullOrWhiteSpace(App.Config.Settings.FeedbackNickname)) return;
            App.Config.Settings.FeedbackNickname = nickname;
            ConfigStore.Save(App.Config);
        }

        private static async Task<Dashboard> GetResultAsync(HttpMethod method, string path, object? body = null)
        {
            string server = ServerEndpoints.Base;
            if (server.Length == 0) return new(false, "请先在设置中配置连接地址。", null, null, null);
            try
            {
                using var request = Request(server, method, path, body);
                using var response = await Http.SendAsync(request).ConfigureAwait(false);
                return await response.Content.ReadFromJsonAsync<Dashboard>().ConfigureAwait(false)
                    ?? new(false, "异常反馈暂不可用。", null, null, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                or NotSupportedException or InvalidOperationException or UriFormatException)
            {
                return new(false, "暂时无法读取异常反馈，请稍后重试。", null, null, null);
            }
        }

        private static HttpRequestMessage Request(string server, HttpMethod method, string path, object? body)
        {
            var request = new HttpRequestMessage(method, server + "/api/feedback" + path);
            request.Headers.Add("X-Device-Code", DeviceIdentity.Code);
            if (body != null) request.Content = JsonContent.Create(body);
            return request;
        }

        private static async Task SendBatchIfDueAsync()
        {
            string server = ServerEndpoints.Base;
            if (server.Length == 0 || string.IsNullOrWhiteSpace(App.Config?.Settings?.FeedbackNickname)) return;
            string endpoint = EndpointKey(server);
            var batch = await RunRecordStore.TakeFeedbackBatchAsync(endpoint, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                .ConfigureAwait(false);
            if (batch == null) return;
            try
            {
                using var request = Request(server, HttpMethod.Post, "/report/batch", batch);
                using var response = await Http.SendAsync(request).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Conflict) return;
                var receipt = await response.Content.ReadFromJsonAsync<BatchReceipt>().ConfigureAwait(false);
                if (receipt == null) return;
                bool accepted = response.IsSuccessStatusCode && receipt.Ok && receipt.LastSequence == batch.Sequence;
                RunRecordStore.CompleteFeedbackBatch(endpoint, batch.Sequence, receipt.LastSequence, accepted);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                or NotSupportedException or InvalidOperationException or UriFormatException) { }
        }
    }
}
