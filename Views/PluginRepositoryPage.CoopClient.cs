using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Windows;
using Microsoft.Win32;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class PluginRepositoryPage
{
    private CancellationTokenSource? _coopClientOperation;

    private void CoopClientDetails_Click(object sender, RoutedEventArgs e) =>
        CoopClientDetails.Visibility = CoopClientDetails.Visibility == Visibility.Visible
            ? Visibility.Collapsed : Visibility.Visible;

    private async void DownloadCoopClient_Click(object sender, RoutedEventArgs e)
    {
        if (!_active || !ShowingClients) return;
        if (_coopClientOperation != null)
        {
            DownloadCoopClient.IsEnabled = false;
            CoopClientStatus.Text = "正在取消下载…";
            _coopClientOperation.Cancel();
            return;
        }
        var dialog = new SaveFileDialog { FileName = CoopClientDownloads.FileName, Filter = "Windows 应用程序|*.exe" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        using var operation = new CancellationTokenSource();
        _coopClientOperation = operation;
        DownloadCoopClient.Content = "取消下载";
        System.Windows.Automation.AutomationProperties.SetName(DownloadCoopClient, "取消下载联机狗粮独立客户端");
        CoopClientProgress.Value = 0;
        CoopClientProgress.IsIndeterminate = true;
        CoopClientProgress.Visibility = Visibility.Visible;
        CoopClientStatus.Visibility = Visibility.Visible;
        CoopClientStatus.Text = "正在获取版本信息并验证发布签名…";
        bool exeSaved = false;
        var progress = new Progress<StandaloneDownload.Transfer>(update =>
        {
            if (_coopClientOperation != operation || operation.IsCancellationRequested || exeSaved) return;
            ShowTransfer(CoopClientProgress, CoopClientStatus, update);
        });
        try
        {
            var release = await CoopClientDownloads.ReadReleaseAsync(operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            CoopClientVersion.Text = $"最新版本 v{release.Version}";
            await CoopClientDownloads.SaveAsync(dialog.FileName, release, operation.Token, progress);
            exeSaved = true;
            CoopClientStatus.Text = $"已校验并保存 v{release.Version} 的 EXE 和使用说明。";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            CoopClientStatus.Text = "下载已取消。";
        }
        catch (OperationCanceledException)
        {
            CoopClientStatus.Text = "连接或下载超时，请检查网络后重试。";
        }
        catch (Exception error)
        {
            App.AppendErrorLog("CoopClient.Download", error);
            CoopClientStatus.Text = error is CoopClientDownloads.GuideSaveException ? error.Message : error switch
            {
                HttpRequestException { StatusCode: { } status } => $"下载源返回 HTTP {(int)status}，请稍后重试。",
                HttpRequestException or EndOfStreamException => "网络连接中断，请检查网络后重试。",
                InvalidDataException or System.Security.Cryptography.CryptographicException => "未通过文件或签名校验，请重新下载。",
                UnauthorizedAccessException or IOException => "文件读写失败，请检查保存位置和磁盘空间后重试。",
                _ => "未能下载或验证独立客户端，请稍后重试。"
            };
        }
        finally
        {
            _coopClientOperation = null;
            CoopClientProgress.IsIndeterminate = false;
            CoopClientProgress.Visibility = Visibility.Collapsed;
            DownloadCoopClient.Content = "下载 EXE 和说明";
            System.Windows.Automation.AutomationProperties.SetName(DownloadCoopClient, "下载联机狗粮独立客户端 EXE 和说明");
            DownloadCoopClient.IsEnabled = true;
        }
    }

    private static void ShowTransfer(System.Windows.Controls.ProgressBar bar,
        System.Windows.Controls.TextBlock status, StandaloneDownload.Transfer update)
    {
        bar.Visibility = Visibility.Visible;
        const double mb = 1024 * 1024;
        double percent = 100.0 * update.Received / update.Total;
        bar.IsIndeterminate = update.Phase == StandaloneDownload.Phase.Connecting;
        bar.Value = percent;
        var speed = update.BytesPerSecond >= mb
            ? $"{update.BytesPerSecond / mb:0.0} MB/s" : $"{update.BytesPerSecond / 1024:0.#} KB/s";
        status.Text = update.Phase switch
        {
            StandaloneDownload.Phase.Connecting => $"正在连接下载源 · {update.Total / mb:0.0} MB",
            StandaloneDownload.Phase.Verifying => "下载完成，正在校验 SHA-256…",
            _ => $"已下载 {Math.Floor(percent)}%  ·  {update.Received / mb:0.0} / {update.Total / mb:0.0} MB"
                + (update.BytesPerSecond > 0 ? $"  ·  {speed}" : "")
        };
    }
}
