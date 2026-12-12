using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.IO;
using SoulLink.Services;

namespace SoulLink.Views
{
    /// <summary>
    /// 米游社扫码登录二维码窗口。
    /// 只做展示与轮询；所有网络/IO 均异步，不阻塞 UI 线程。
    /// </summary>
    public partial class MiyousheQrWindow : Window
    {
        private readonly string _account;
        private readonly string _region;
        private readonly CancellationTokenSource _cts = new();
        private string _session = "";
        private readonly MiyousheClient? _community;
        private MiyousheClient.CommunityQr? _communityQr;
        private bool _closed;

        public MiyousheQrWindow(string account, string region = "cn")
            : this(account, region, false) { }

        public MiyousheQrWindow(string account, string region, bool communityOnly)
        {
            if (communityOnly && region != "cn") throw new ArgumentException("仅国服支持酒馆授权");
            InitializeComponent();
            _account = account;
            _region = region == "os" ? "os" : "cn";
            AccountText.Text = account + " · " + (_region == "os" ? "国际服" : "国服");
            if (communityOnly)
            {
                _community = MiyousheService.Client();
                Title = "米游社酒馆扫码授权";
                AccountText.Text += " · 请使用当前登录的同一账号";
            }
            Loaded += async (_, __) => await BeginAsync();
            Closed += (_, _) =>
            {
                _closed = true;
                _cts.Cancel();
                MiyousheService.CancelQr(_session);
                _communityQr = null;
                QrImage.Source = null;
                _cts.Dispose();
            };
        }

        private async Task BeginAsync()
        {
            try
            {
                StatusText.Text = "正在生成二维码…";
                MiyousheService.CancelQr(_session);
                QrImage.Source = null;
                if (_community != null)
                {
                    var qr = await _community.CreateCommunityQrAsync(_account, _cts.Token);
                    if (_closed) return;
                    _communityQr = qr;
                    ShowQr(qr.Png);
                }
                else
                {
                    var qr = await MiyousheService.BeginQrAsync(_account, _region, _cts.Token);
                    if (_closed) { MiyousheService.CancelQr(qr.Session); return; }
                    _session = qr.Session;
                    ShowQr(qr.QrPngBase64);
                }
                StatusText.Text = "请用米游社 App 扫码，并在手机端确认";
                await PollLoopAsync();
            }
            catch (OperationCanceledException) when (_closed) { }
            catch (Exception ex)
            {
                if (_closed) return;
                _communityQr = null;
                QrImage.Source = null;
                StatusText.Text = ex switch
                {
                    MiyousheRequestException { Retcode: -3501 } => "二维码已过期，请重新生成",
                    MiyousheRequestException { Retcode: -3505 } => "扫码已取消",
                    MiyousheRequestException { IsRisk: true } => "请求受限，请在官方 App 中核对",
                    MiyousheRequestException request => $"授权未成功（错误码 {request.Retcode}）",
                    InvalidOperationException or InvalidDataException => ex.Message,
                    _ => "暂时无法完成扫码，请检查网络后重新生成二维码"
                };
                BtnRegen.Visibility = Visibility.Visible;
            }
        }

        private void ShowQr(string pngBase64)
        {
            try
            {
                byte[] bytes = Convert.FromBase64String(pngBase64);
                using var ms = new MemoryStream(bytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                QrImage.Source = bmp;
            }
            catch { throw new InvalidDataException("二维码显示失败，请重新生成"); }
        }

        private async Task PollLoopAsync()
        {
            while (!_closed && !_cts.IsCancellationRequested)
            {
                string status = _community != null
                    ? await _community.PollCommunityQrAsync(_communityQr!, _cts.Token)
                    : (await MiyousheService.PollQrAsync(_session, _cts.Token)).Status;
                if (_closed) return;
                switch (status)
                    {
                        case "Confirmed":
                            StatusText.Text = "扫码成功，凭据已加密保存";
                            Close();
                            return;
                        case "Scanned":
                            StatusText.Text = "已扫码，请在手机上确认";
                            break;
                        default:
                            StatusText.Text = "等待扫码…";
                            break;
                    }
                await Task.Delay(TimeSpan.FromSeconds(2), _cts.Token);
            }
        }

        private async void BtnRegen_Click(object sender, RoutedEventArgs e)
        {
            BtnRegen.Visibility = Visibility.Collapsed;
            await BeginAsync();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
    }
}
