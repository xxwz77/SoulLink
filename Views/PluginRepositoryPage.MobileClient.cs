using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class PluginRepositoryPage
{
    private readonly MobileClient[] _mobileClients = [new(ios: false), new(ios: true)];

    private sealed class MobileClient(bool ios) : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public bool Ios => ios;
        public string Name => ios ? "SoulLink iOS 客户端" : "SoulLink Android 客户端";
        public string Action => ios ? "下载 IPA" : "下载 APK";
        public string DownloadLabel => $"{Name}，{Action}";
        public string DetailsLabel => $"查看 {Name} 详情";
        public string FolderLabel => $"打开 {Name} 下载文件夹";
        public string Hint => ios ? "未签名 IPA，需自行签名 · 点击查看详情" : "新用户可直接下载正式版 APK，无需先绑定 · 点击查看详情";
        public string Details => ios
            ? "下载正式版 IPA 后，请使用自己的签名工具签名，再侧载到 iPhone 或 iPad。"
            : "把 APK 传到安卓手机，打开文件并按提示安装。已安装的用户仍可通过原入口检查更新。";
        public string DirectoryPath => MobileClientDownload.DirectoryFor(ios);
        public string Location => $"下载位置　{DirectoryPath}";
        public string VersionLabel { get; private set; } = "";
        public bool Expanded { get; private set; }
        public string? Status { get; private set; }
        public bool HasError { get; private set; }
        public CancellationTokenSource? Operation { get; private set; }
        public bool CanDownload => Operation == null;
        public bool CanOpen => CanDownload && Directory.Exists(DirectoryPath);

        public void SetVersion(string label)
        {
            VersionLabel = label;
            PropertyChanged?.Invoke(this, new(nameof(VersionLabel)));
        }

        public void ToggleDetails()
        {
            Expanded = !Expanded;
            PropertyChanged?.Invoke(this, new(nameof(Expanded)));
        }

        public void SetStatus(string? message, bool error = false, CancellationTokenSource? operation = null)
        {
            Status = message;
            HasError = error;
            Operation = operation;
            PropertyChanged?.Invoke(this, new(null));
        }
    }

    private void MobileClientDetails_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MobileClient client }) client.ToggleDetails();
    }

    private async void DownloadMobileClient_Click(object sender, RoutedEventArgs e)
    {
        if (!_active || !ShowingClients || sender is not Button { DataContext: MobileClient { CanDownload: true } client }) return;
        using var operation = new CancellationTokenSource();
        client.SetStatus("正在下载并校验正式版…", operation: operation);
        try
        {
            var path = await MobileClientDownload.DownloadAsync(client.Ios, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            client.SetStatus($"已校验并保存 {Path.GetFileName(path)}。");
        }
        catch (Exception) when (operation.IsCancellationRequested) { client.SetStatus(null); }
        catch (Exception ex)
        {
            client.SetStatus(ex switch
            {
                InvalidDataException => ex.Message,
                OperationCanceledException => "下载超时，请稍后重试。",
                UnauthorizedAccessException => "没有写入下载文件夹的权限。",
                _ => "下载失败，请检查网络和可用磁盘空间后重试。",
            }, error: true);
        }
    }

    private void OpenMobileClientFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!_active || !ShowingClients || sender is not Button { DataContext: MobileClient { CanDownload: true } client }) return;
        try
        {
            if (!Directory.Exists(client.DirectoryPath)) throw new DirectoryNotFoundException();
            using var folder = Process.Start(new ProcessStartInfo(client.DirectoryPath) { UseShellExecute = true });
        }
        catch (Exception)
        {
            client.SetStatus("无法打开下载文件夹，请检查上方路径。", error: true);
        }
    }
}
