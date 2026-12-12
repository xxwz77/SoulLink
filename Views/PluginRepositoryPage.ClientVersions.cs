using System;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class PluginRepositoryPage
{
    private CancellationTokenSource? _clientVersions;

    private void LoadClientVersions()
    {
        // Module catalog notifications can refresh the page repeatedly during one visit.
        if (_clientVersions != null) return;
        _clientVersions = new();
        var token = _clientVersions.Token;
        LoadRemoteClientCard();
        _ = ShowVersionAsync(async () => await CoopClientDownloads.GetVersionAsync(token),
            label => CoopClientVersion.Text = label, token);
        _ = ShowVersionAsync(() => Task.Run(() => RemoteClientDownloads.FindRelease()?.Version, token),
            label => RemoteClientVersion.Text = label, token);
        foreach (var client in _mobileClients)
        {
            _ = ShowVersionAsync(async () =>
            {
                var release = await MobileClientDownload.GetReleaseAsync(client.Ios, token);
                return release.Build == null ? release.Version : $"{release.Version}（构建 {release.Build}）";
            }, client.SetVersion, token);
        }
    }

    private static async Task ShowVersionAsync(Func<Task<string?>> read, Action<string> show, CancellationToken token)
    {
        show("正在查询版本…");
        string? version;
        try { version = await read(); }
        catch (Exception) { version = null; }
        if (!token.IsCancellationRequested)
            show(version == null ? "暂时无法获取版本" : $"最新版本 v{version}");
    }

    private void StopClientVersions()
    {
        _clientVersions?.Cancel();
        _clientVersions?.Dispose();
        _clientVersions = null;
    }
}
