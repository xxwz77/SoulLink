using System;
using System.IO;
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
        if (!_active || _category != "soullink" || _coopClientOperation != null) return;
        var dialog = new SaveFileDialog { FileName = CoopClientDownloads.FileName, Filter = "Windows 应用程序|*.exe" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        using var operation = new CancellationTokenSource();
        _coopClientOperation = operation;
        DownloadCoopClient.IsEnabled = false;
        CoopClientStatus.Visibility = Visibility.Visible;
        CoopClientStatus.Text = "正在下载并校验 EXE…";
        bool exeSaved = false;
        try
        {
            await CoopClientDownloads.SaveAsync(dialog.FileName, operation.Token);
            exeSaved = true;
            await CoopClientDownloads.SaveReadmeAsync(Path.GetDirectoryName(dialog.FileName)!);
            CoopClientStatus.Text = "已校验并保存 EXE，使用说明在同一目录。";
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error)
        {
            App.AppendErrorLog("CoopClient.Download", error);
            CoopClientStatus.Text = exeSaved ? "EXE 已保存，使用说明写入失败。" : "未能下载或验证独立客户端。";
        }
        finally
        {
            _coopClientOperation = null;
            DownloadCoopClient.IsEnabled = true;
        }
    }
}
