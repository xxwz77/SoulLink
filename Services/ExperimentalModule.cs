using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services;

internal interface IExperimentalBgi
{
    Task<BgiUpdater.UpdateTask?> CaptureAsync(BgiEditorRuntime.Target target, int processId, long started,
        Action<string> log, CancellationToken ct);
}

internal static class ExperimentalModule
{
    internal const string Id = "experimental";
    internal static IExperimentalBgi? Active => DesktopPlugins.GetActive(Id) as IExperimentalBgi;
    internal static bool Enabled => Active != null;

    internal const string FreeRdpId = "freerdp";
    private static IExperimentalRdpRender? ActiveFreeRdp =>
        DesktopPlugins.GetActive(FreeRdpId) is IExperimentalRdpRender { HasRenderClient: true } render ? render : null;

    internal static IExperimentalRdpRender? RenderFeature => Enabled ? ActiveFreeRdp : null;

    internal static string FreeRdpUnavailableReason => (Enabled, ActiveFreeRdp != null) switch
    {
        (true, _) => "请在「模块仓库」安装并启用 FreeRDP。",
        (false, true) => "FreeRDP 已启用。请在「模块仓库」启用 Experimental。",
        _ => "请在「模块仓库」启用 Experimental，并安装和启用 FreeRDP。"
    };

    internal static BgiAfterUpdateAction EffectiveAction(AppSettings settings, string user, string exe)
    {
        var action = settings.GetBgiUpdateAction(user, exe);
        return action.Mode == BgiAfterUpdateMode.ResumeOriginal && !Enabled ? new() : action;
    }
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
