using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

// Retained for loading previously signed Experimental modules.
internal interface IExperimentalBgi
{
    Task<BgiUpdater.UpdateTask?> CaptureAsync(BgiEditorRuntime.Target target, int processId, long started,
        Action<string> log, CancellationToken ct);
}

internal static class ExperimentalModule
{
    internal const string Id = "experimental";
    internal static bool Enabled => DesktopPlugins.GetActive(Id) is not (null or CommunityDesktopModule);

    internal const string FreeRdpId = "freerdp";
    internal static IExperimentalRdpRender? RenderFeature =>
        DesktopPlugins.GetActive(FreeRdpId) is IExperimentalRdpRender { HasRenderClient: true } render ? render : null;

    internal static string FreeRdpUnavailableReason => "请在「模块仓库」安装并启用 FreeRDP。";
}

internal static partial class RemoteLink
{
    internal static async Task<object> AndroidExperimentalGrantAsync()
    {
        ActiveAccount? account;
        lock (Sync) account = _activeAccount;
        var inactive = new { ok = true, experimentalEnabled = false, grant = "" };
        if (account == null || !ExperimentalModule.Enabled) return inactive;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(account.Lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var result = await RequestAsync<JsonElement>(account.Endpoint, $"devices/{BoundDeviceId(account)}/android-experimental",
                HttpMethod.Post, account.Token, new { }, timeout.Token).ConfigureAwait(false);
            if (!ReferenceEquals(account, DesktopPluginSession) || !ExperimentalModule.Enabled ||
                !result.TryGetProperty("experimentalEnabled", out var enabled) || enabled.ValueKind != JsonValueKind.True ||
                !result.TryGetProperty("grant", out var grant) || grant.GetString() is not { Length: > 32 and < 128 } token)
                return inactive;
            return new { ok = true, experimentalEnabled = true, grant = token };
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            return inactive;
        }
    }
}
