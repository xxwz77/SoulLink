using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class PluginRepositoryPage
{
    private CancellationTokenSource? _remoteClientOperation;
    private RemoteClientDownloads.Downloaded? _remoteClientDownload;

    private int _remoteReleaseRequest;
    private string? _remoteReleaseNotes;

    private async Task LoadRemoteClientReleaseAsync(CancellationToken token)
    {
        int request = ++_remoteReleaseRequest;
        RemoteClientVersion.Text = "正在查询版本…";
        SetRemoteClientNotes(null);
        try
        {
            var release = await RemoteClientDownloads.ReadReleaseAsync(token);
            if (!token.IsCancellationRequested && request == _remoteReleaseRequest)
                SetRemoteClientRelease(release.Version, release.Notes);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && request == _remoteReleaseRequest)
                RemoteClientVersion.Text = ex is System.IO.InvalidDataException
                    ? "发布记录校验失败" : "暂时无法获取版本";
        }
    }

    private void SetRemoteClientRelease(string version, string? notes)
    {
        RemoteClientVersion.Text = $"最新版本 v{version}";
        SetRemoteClientNotes(notes == null ? null : $"v{version}\n{notes}\n\n");
    }

    private void SetRemoteClientNotes(string? notes)
    {
        _remoteReleaseNotes = notes;
        if (RemoteClientNotes.Visibility == Visibility.Visible)
            RemoteClientNotes.Text = notes + RemoteClientInstructions;
    }

    private const string RemoteClientInstructions = "下载 EXE 后，可通过「打开文件夹」找到文件。可将 EXE 复制到其他 Windows 电脑直接启动。";

    private void LoadRemoteClientCard()
    {
        _remoteClientDownload = RemoteClientDownloads.FindDownloaded();
        RefreshRemoteClientCard();
    }

    private void RefreshRemoteClientCard()
    {
        bool busy = _remoteClientOperation != null;
        DownloadRemoteClient.IsEnabled = !busy;
        OpenRemoteClientFolder.IsEnabled = !busy && _remoteClientDownload != null;
        RemoteClientLocation.Text = _remoteClientDownload is { } download
            ? $"已下载 v{download.Version.ToString(3)} · {download.Directory}"
            : $"下载位置　{RemoteClientDownloads.Root}";
    }

    private async void DownloadRemoteClient_Click(object sender, RoutedEventArgs e) => await AccessRemoteClientAsync(download: true);

    private async void OpenRemoteClientFolder_Click(object sender, RoutedEventArgs e) => await AccessRemoteClientAsync(download: false);

    private void RemoteClientDetails_Click(object sender, RoutedEventArgs e)
    {
        if (RemoteClientNotes.Visibility == Visibility.Visible)
        {
            RemoteClientNotes.Visibility = Visibility.Collapsed;
            return;
        }
        RemoteClientNotes.Text = _remoteReleaseNotes + RemoteClientInstructions;
        RemoteClientNotes.Visibility = Visibility.Visible;
    }

    private async Task AccessRemoteClientAsync(bool download)
    {
        if (!_active || !ShowingClients || _remoteClientOperation != null) return;
        using var operation = new CancellationTokenSource();
        _remoteClientOperation = operation;
        ShowRemoteClientStatus(download ? "正在核对远控客户端版本和文件…" : "正在核对已下载文件…");
        RefreshRemoteClientCard();
        try
        {
            var saved = _remoteClientDownload;
            if (download)
            {
                var progress = new Progress<StandaloneDownload.Transfer>(update =>
                {
                    if (_remoteClientOperation == operation && !operation.IsCancellationRequested)
                        ShowTransfer(RemoteClientProgress, RemoteClientStatus, update);
                });
                saved = await RemoteClientDownloads.DownloadAsync(operation.Token, progress);
            }
            else if (saved != null) await RemoteClientDownloads.VerifyDownloadedAsync(saved, operation.Token);
            if (saved == null || operation.IsCancellationRequested) return;
            if (download && ShowingClients)
            {
                ++_remoteReleaseRequest;
                SetRemoteClientRelease(saved.Version.ToString(3), saved.Notes);
            }
            _remoteClientDownload = saved;
            ShowRemoteClientStatus(download ? "已校验并保存 EXE。" : null);
            if (!ShowingClients) return;
            using var folder = Process.Start(new ProcessStartInfo(saved.Directory) { UseShellExecute = true });
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (OperationCanceledException) { ShowRemoteClientStatus("连接或下载超时，请检查网络后重试。", error: true); }
        catch (Exception ex)
        {
            if (!operation.IsCancellationRequested)
                ShowRemoteClientStatus($"{(download ? "下载失败" : "无法打开文件夹")}。{ex.Message}", error: true);
        }
        finally
        {
            _remoteClientOperation = null;
            RemoteClientProgress.IsIndeterminate = false;
            RemoteClientProgress.Visibility = Visibility.Collapsed;
            if (operation.IsCancellationRequested) ShowRemoteClientStatus(null);
            if (_active) RefreshRemoteClientCard();
        }
    }

    private void ShowRemoteClientStatus(string? message, bool error = false)
    {
        RemoteClientStatus.Text = message;
        RemoteClientStatus.SetResourceReference(TextBlock.ForegroundProperty, error ? "RoseBrush" : "TextSecondary");
        RemoteClientStatus.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
    }
}
