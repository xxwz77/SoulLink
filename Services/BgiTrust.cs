using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    internal static string BgiTrustDevice { get { lock (Sync) return _activeAccount is { } account ? BoundDeviceId(account) : ""; } }

    internal static async Task<JsonElement> TrustRequestAsync(string path, object? body, CancellationToken ct)
    {
        ActiveAccount account;
        lock (Sync) account = _activeAccount ?? throw new InvalidOperationException("请先登录 SoulLink。");
        using var life = CancellationTokenSource.CreateLinkedTokenSource(account.Lifetime.Token, ct);
        var result = await RequestAsync<JsonElement>(account.Endpoint, "bgi-trust/" + path,
            body == null ? HttpMethod.Get : HttpMethod.Post, account.Token, body, life.Token).ConfigureAwait(false);
        life.Token.ThrowIfCancellationRequested();
        if (!result.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            throw new InvalidOperationException(result.TryGetProperty("error", out var error) ? error.GetString() : "授权已失效。");
        return result;
    }
}

internal static class BgiTrust
{
    internal const string ModuleId = "bgi-trusted-update";
    internal static bool Enabled => DesktopPlugins.IsModuleRunning(ModuleId);
    internal static string AccountPageUrl()
    {
        if (!Enabled || !Uri.TryCreate(RemoteLink.State.Endpoint, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0) return "";
        return new Uri(endpoint, "/api/remote/browser/").AbsoluteUri;
    }
    internal static async Task ReceiveAsync(CancellationToken ct)
    {
        string device = RemoteLink.BgiTrustDevice;
        if (!Enabled || !RemoteLink.IsIdentifier(device)) return;
        string? id = null;
        try
        {
            var reply = await RemoteLink.TrustRequestAsync("claim/" + device + "?logs=1", new { }, ct).ConfigureAwait(false);
            if (reply.GetProperty("job") is not { ValueKind: JsonValueKind.Object } job) return;
            id = job.GetProperty("id").GetString();
            if (!RemoteLink.IsIdentifier(id)) return;
            var account = job.GetProperty("target").GetString()!;
            if (job.TryGetProperty("kind", out var kind) && kind.GetString() == "logs")
            {
                await BgiTrustLogs.SendAsync(device, id, account, job.GetProperty("day").GetString(), ct).ConfigureAwait(false);
                return;
            }
            string version = job.GetProperty("version").GetString()!;
            var url = new Uri(job.GetProperty("url").GetString()!, UriKind.Absolute);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(40));
            var token = deadline.Token;
            // The friend chooses a mirror. The expected digest and size come independently from the BGI release.
            var release = await BgiOnlineSources.FindTrustedReleaseAsync(version, token).ConfigureAwait(false);
            var binding = await Application.Current.Dispatcher.InvokeAsync(() => MobileUpdateService.TrustedBgiTarget(account));
            if (binding == null) throw new InvalidOperationException("会话的 BetterGI 安装目录不可用。");
            void CheckLocal()
            {
                token.ThrowIfCancellationRequested();
                if (!Enabled || RemoteLink.BgiTrustDevice != device ||
                    Application.Current.Dispatcher.Invoke(() => MobileUpdateService.TrustedBgiTarget(account)) != binding)
                    throw new InvalidOperationException("授权或目标会话已变更。");
            }
            CheckLocal();
            var staging = Directory.CreateTempSubdirectory("SoulLink_TrustedBgi_");
            try
            {
                string path = await BgiOnlineSources.DownloadTrustedMirrorAsync(release, url, staging.FullName, token).ConfigureAwait(false);
                void RecheckGrant()
                {
                    CheckLocal();
                    RemoteLink.TrustRequestAsync($"active/{device}/{id}", null, token).GetAwaiter().GetResult();
                }
                var target = new BgiUpdater.Target { UserName = binding.Value.User, BgiExePath = binding.Value.Path,
                    RequireAccess = RecheckGrant, BeginCommit = RecheckGrant };
                var result = await BgiUpdater.UpdateBatchAsync([target], path, binding.Value.Backup,
                    _ => { }, ct: token, requireClosedBgi: true).ConfigureAwait(false);
                if (result.Count != 1 || !result[0].Ok) throw new InvalidOperationException("更新失败，请检查目标 BGI 是否已关闭。");
            }
            finally
            {
                try { staging.Delete(recursive: true); }
                catch (Exception ex) { App.AppendErrorLog("BgiTrust.Staging", ex); }
            }
            await RemoteLink.TrustRequestAsync($"finish/{device}/{id}", new { state = "success", message = "BGI 已更新到 " + version }, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!RemoteLink.IsIdentifier(id)) return; // A disconnected host retries on the next shared tick.
            LogBus.Warn("BGI 授信更新失败", ex.Message);
            try
            {
                await RemoteLink.TrustRequestAsync($"finish/{device}/{id}", new { state = "failed",
                    message = ex is InvalidOperationException ? ex.Message[..Math.Min(ex.Message.Length, 240)] : "获取或校验安装包失败" }, ct);
            }
            catch (Exception reportError) { App.AppendErrorLog("BgiTrust.Report", reportError); }
        }
    }
}

internal static partial class MobileUpdateService
{
    internal static (string User, string Path, bool Backup)? TrustedBgiTarget(string id) =>
        ResolveBinding(App.Config, id, Bgi) is { } b && BindingAvailable(b)
            ? (b.User, b.Exe, App.Config.Settings.BgiBackupUserBeforeUpdate) : null;
}
