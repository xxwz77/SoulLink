using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Relay;

namespace SoulLink.Services;

public static partial class WebServer
{
    private static readonly HttpClient LiveDiagnosticsClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
    });
    private static readonly JsonSerializerOptions LiveDiagnosticsJson = new(JsonSerializerDefaults.Web);

    private sealed record AgentLiveDiagnostics(bool Ok, string Account, int Session, int Pid, int Port,
        bool RemoteControlEnabled, bool CloudEncoding, int StreamVersion, string? CaptureBackend,
        int CaptureWidth, int CaptureHeight, double ActualFps, double ConfiguredFps,
        string? LiveVideoStage, string? CloudVideoStage, string? CloudCaptureBackend, int CloudWidth, int CloudHeight,
        StreamHealthSnapshot? LiveHealth, StreamHealthSnapshot? CloudHealth);

    private static async Task HandleLiveDiagnosticsAsync(HttpListenerContext context, string method)
    {
        if (!IsAuthorized(context))
        {
            await WriteJson(context, new { ok = false, error = "未登录" }, 401).ConfigureAwait(false);
            return;
        }
        var ids = context.Request.QueryString.GetValues("sessionId");
        if (method != "GET" || ids is not { Length: 1 } ||
            !int.TryParse(ids[0], NumberStyles.None, CultureInfo.InvariantCulture, out int session) || session <= 0)
        {
            await WriteJson(context, new { ok = false, error = "会话编号无效" }, 400).ConfigureAwait(false);
            return;
        }
        await WriteJson(context, await LiveDiagnosticsAsync(session, CancellationToken.None).ConfigureAwait(false))
            .ConfigureAwait(false);
    }

    internal static async Task<object> LiveDiagnosticsAsync(int session, CancellationToken cancellationToken, bool preferCloud = false)
    {
        var target = FindRemoteAgent(session);
        if (target == null) return new { ok = true, stage = "agent_unavailable" };
        var agent = target.Value;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{agent.Port}/api/info");
        if (agent.Token.Length > 0) request.Headers.Add(WebDirect.TokenHeader, agent.Token);

        try
        {
            using var response = await LiveDiagnosticsClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return new { ok = true, stage = "agent_rejected", agentHttpStatus = (int)response.StatusCode };
            var info = JsonSerializer.Deserialize<AgentLiveDiagnostics>(
                await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false), LiveDiagnosticsJson);
            if (info is not { Ok: true } || info.Pid != agent.Pid || info.Port != agent.Port || info.Session != session ||
                !string.Equals(info.Account, agent.AccountId, StringComparison.OrdinalIgnoreCase) ||
                FindRemoteAgent(session) != target)
                return new { ok = true, stage = "agent_rejected" };
            if (!info.RemoteControlEnabled) return new { ok = true, stage = "agent_disabled" };

            bool cloud = preferCloud && info.CloudVideoStage is ("waiting_capture" or "waiting_encode" or "encoding" or "encode_error");
            string legacyStage = info.LiveVideoStage is "waiting_capture" or "waiting_encode" or "capturing" or "capture_error" or "encode_error"
                ? info.LiveVideoStage : info.ActualFps > 0 ? "capturing" : "waiting_capture";
            return new
            {
                ok = true,
                stage = cloud ? info.CloudVideoStage : legacyStage,
                captureBackend = SafeCaptureBackend(cloud ? info.CloudCaptureBackend : info.CaptureBackend),
                captureWidth = cloud ? info.CloudWidth : info.CaptureWidth,
                captureHeight = cloud ? info.CloudHeight : info.CaptureHeight,
                actualFps = !cloud && legacyStage == "capturing" ? info.ActualFps : (double?)null,
                configuredFps = cloud ? (double?)null : info.ConfiguredFps,
                health = SafeHealth(cloud ? info.CloudHealth : info.LiveHealth),
                cloudEncoding = info.CloudEncoding,
                streamVersion = info.StreamVersion,
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new { ok = true, stage = "agent_timeout" };
        }
        catch (HttpRequestException)
        {
            return new { ok = true, stage = "agent_unreachable" };
        }
        catch (JsonException)
        {
            return new { ok = true, stage = "agent_rejected" };
        }
    }

    private static object? SafeHealth(StreamHealthSnapshot? health)
        => health is null ? null : new
        {
            encoder = health.Encoder is "NVENC-SDK" or "MF-Frame-H264-HW" or "MF-Frame-H264-SW" ? health.Encoder : null,
            firstFrameMs = health.FirstFrameMs is >= 0 ? health.FirstFrameMs : null,
            captureMisses = Math.Max(0, health.CaptureMisses),
            encoderWaits = Math.Max(0, health.EncoderWaits),
            queueDrops = Math.Max(0, health.QueueDrops),
            queueAgeMs = health.QueueAgeMs is >= 0 ? health.QueueAgeMs : null,
            queuePeakMs = health.QueuePeakMs is >= 0 ? health.QueuePeakMs : null,
            captureMs = health.CaptureMs is >= 0 ? health.CaptureMs : null,
            convertMs = health.ConvertMs is >= 0 ? health.ConvertMs : null,
            encodeCallMs = health.EncodeCallMs is >= 0 ? health.EncodeCallMs : null,
            timingAgeMs = health.TimingAgeMs is >= 0 ? health.TimingAgeMs : null,
        };

    private static string? SafeCaptureBackend(string? backend) => backend switch
    {
        "DXGI-DDA" or "WGC" or "BitBlt" => backend,
        _ => null,
    };
}
