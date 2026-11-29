using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using SoulLink.Services;

namespace SoulLink.Views
{
    public partial class ReleaseNotesWindow : Window
    {
        private readonly Func<Task<CloudUpdater.Manifest?>> _checkRelease;
        private readonly string _history;
        private CloudUpdater.Manifest? _installableUpdate;
        private CancellationTokenSource? _download;
        private bool _checking;
        private bool _closed;

        internal ReleaseNotesWindow(Func<Task<CloudUpdater.Manifest?>> checkRelease)
        {
            InitializeComponent();
            _checkRelease = checkRelease;
            Height = Math.Clamp(SystemParameters.WorkArea.Height - 32, MinHeight, Height);
            _history = ReleaseNotesDocument.ReadHistory();
            ShowHistory();
            Loaded += async (_, _) => await CheckAsync();
        }

        private async Task CheckAsync()
        {
            if (_closed || _checking || _download != null) return;
            _checking = true;
            _installableUpdate = null;
            UpdateButton.Content = "检查更新";
            UpdateButton.IsEnabled = false;
            DownloadProgress.Value = 0;
            DownloadLinkPanel.Visibility = Visibility.Collapsed;
            ShowStatus("正在检查更新…");
            try
            {
                var release = await _checkRelease();
                if (_closed) return;
                if (release == null)
                {
                    ShowStatus("暂未找到可下载的正式版。当前版本 v" + CloudUpdater.CurrentVersion);
                    return;
                }

                PackageUrl.Text = CloudUpdater.CoreDownloadUrl(release);
                CopyLinkButton.Content = "复制链接";
                DownloadLinkPanel.Visibility = Visibility.Visible;
                if (CloudUpdater.IsNewer(release))
                {
                    ShowHistory(release);
                    if (!CloudUpdater.IsDevelopmentBuild)
                    {
                        _installableUpdate = release;
                        ShowStatus($"发现新版本 v{release.Version} · 当前 v{CloudUpdater.CurrentVersion}");
                    }
                    else
                    {
                        ShowStatus($"最新正式版 v{release.Version} · 当前 DEV v{CloudUpdater.CurrentVersion}");
                    }
                }
                else
                {
                    string status = release.Version == CloudUpdater.CurrentVersion
                        ? $"当前 v{CloudUpdater.CurrentVersion} 已是最新版本"
                        : $"当前 v{CloudUpdater.CurrentVersion} · 最新正式版 v{release.Version}";
                    ShowStatus(status);
                }
            }
            catch (Exception ex)
            {
                if (!_closed)
                    ShowStatus(ex is InvalidDataException ? "正式版缺少可验证的更新包，请稍后重试。"
                        : "暂时无法检查更新，请检查网络后重试。", error: true);
            }
            finally
            {
                _checking = false;
                if (!_closed)
                {
                    UpdateButton.Content = _installableUpdate == null ? "重新检查" : "更新";
                    UpdateButton.IsEnabled = true;
                }
            }
        }

        private void ShowHistory(CloudUpdater.Manifest? latest = null)
        {
            string history = _history;
            if (!string.IsNullOrWhiteSpace(latest?.Notes))
            {
                string notes = latest.Notes.Trim();
                string heading = "## v" + latest.Version;
                if (!notes.StartsWith(heading + "\n", StringComparison.Ordinal)
                    && !notes.StartsWith(heading + "\r\n", StringComparison.Ordinal))
                    notes = heading + "\n" + notes;
                history = notes + "\n\n" + _history;
            }
            HistoryViewer.Document = ReleaseNotesDocument.Render(history, "暂无更新记录。");
        }

        private async void Update_Click(object sender, RoutedEventArgs e)
        {
            if (_download != null || _checking) return;
            if (_installableUpdate == null)
            {
                await CheckAsync();
                return;
            }

            using var download = new CancellationTokenSource();
            _download = download;
            UpdateButton.IsEnabled = false;
            CancelDownloadButton.IsEnabled = true;
            CancelDownloadButton.Visibility = Visibility.Visible;
            DownloadProgress.Value = 0;
            DownloadProgress.IsIndeterminate = true;
            ShowStatus("正在连接下载…");
            var progress = new Progress<double>(value =>
            {
                if (_closed || _download != download || download.IsCancellationRequested) return;
                DownloadProgress.IsIndeterminate = false;
                DownloadProgress.Value = Math.Clamp(value, 0, 1) * 100;
                ShowStatus(value >= 1 ? "正在校验更新包…" : $"正在下载 {DownloadProgress.Value:0}%");
            });

            string? package = null;
            try
            {
                package = await CloudUpdater.DownloadAsync(_installableUpdate, progress, download.Token);
                download.Token.ThrowIfCancellationRequested();
                ShowStatus("校验完成，正在启动更新…");
                string? failure = CloudUpdater.StartInstaller(package);
                if (failure != null)
                {
                    ShowStatus(failure, error: true);
                    return;
                }

                package = null; // The installer owns the package after launch.
                DialogResult = true;
            }
            catch (OperationCanceledException) when (download.IsCancellationRequested)
            {
                if (!_closed) ShowStatus("已取消下载。");
            }
            catch (Exception ex)
            {
                if (!_closed) ShowStatus(DownloadError(ex), error: true);
            }
            finally
            {
                CloudUpdater.RemoveDownloadedPackage(package);
                _download = null;
                if (!_closed)
                {
                    DownloadProgress.IsIndeterminate = false;
                    DownloadProgress.Value = 0;
                    CancelDownloadButton.Visibility = Visibility.Collapsed;
                    UpdateButton.Content = "重试更新";
                    UpdateButton.IsEnabled = true;
                }
            }
        }

        private static string DownloadError(Exception ex) => ex switch
        {
            InvalidDataException => "更新包校验失败，请重试。",
            HttpRequestException or OperationCanceledException => "下载连接失败，请检查网络后重试。",
            IOException or UnauthorizedAccessException => "无法写入更新包，请检查磁盘空间和文件权限。",
            _ => "更新失败，请稍后重试。"
        };

        private void ShowStatus(string message, bool error = false)
        {
            StatusText.Text = message;
            StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
                error ? "AmberBrush" : "TextSecondary");
        }

        private void CancelDownload_Click(object sender, RoutedEventArgs e)
        {
            _download?.Cancel();
            CancelDownloadButton.IsEnabled = false;
        }

        private void CopyLink_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(PackageUrl.Text)) return;
            try
            {
                Clipboard.SetText(PackageUrl.Text);
                CopyLinkButton.Content = "已复制";
            }
            catch (ExternalException)
            {
                CopyLinkButton.Content = "复制失败";
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _closed = true;
            _download?.Cancel();
            base.OnClosed(e);
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => DragMove();

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
