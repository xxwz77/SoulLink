using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using Microsoft.Web.WebView2.Wpf;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class HoYoLabLoginWindow : Window
{
    private readonly string _account;
    private readonly CancellationTokenSource _closed = new();

    public HoYoLabLoginWindow(string account)
    {
        InitializeComponent();
        _account = account;
        Status.Text = $"在官方页面登录后点「验证并绑定」。SoulLink 将加密保存登录状态，供 {account} 读取角色和札记。";
        Browser.CreationProperties = new CoreWebView2CreationProperties {
            UserDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SoulLink", "HoYoLAB"),
            ProfileName = "Login-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account)))[..24],
            IsInPrivateModeEnabled = true };
        Loaded += InitializeBrowser;
        Closed += (_, _) => { _closed.Cancel(); Browser.Dispose(); };
    }

    private async void InitializeBrowser(object sender, RoutedEventArgs args)
    {
        try
        {
            await Browser.EnsureCoreWebView2Async();
            if (_closed.IsCancellationRequested) return;
            var core = Browser.CoreWebView2;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.NavigationStarting += (_, e) => {
                if (!OfficialPage(e.Uri, out var host)) { e.Cancel = true; return; }
                Address.Text = host;
            };
            core.NewWindowRequested += (browser, e) => {
                e.Handled = true;
                if (OfficialPage(e.Uri, out _)) core.Navigate(e.Uri);
            };
            core.Navigate("https://www.hoyolab.com/home");
            Confirm.IsEnabled = true;
        }
        catch (Exception) when (!_closed.IsCancellationRequested)
        { Status.Text = "官方网页未能打开，请确认 Microsoft Edge WebView2 Runtime 已安装，再重新打开登录窗口。"; }
        catch (Exception) when (_closed.IsCancellationRequested) { }
    }

    private static bool OfficialPage(string url, out string host)
    {
        host = "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        host = uri.IdnHost;
        return host == "hoyolab.com" || host.EndsWith(".hoyolab.com", StringComparison.OrdinalIgnoreCase) ||
               host == "hoyoverse.com" || host.EndsWith(".hoyoverse.com", StringComparison.OrdinalIgnoreCase);
    }

    private async void Confirm_Click(object sender, RoutedEventArgs args)
    {
        Confirm.IsEnabled = false;
        try
        {
            var session = await Browser.CoreWebView2.CookieManager.GetCookiesAsync(
                "https://sg-public-api.hoyolab.com/binding/api/getUserGameRolesByCookie");
            _closed.Token.ThrowIfCancellationRequested();
            var permitted = session.Where(c => c.Name is "account_id_v2" or "account_id" or "account_mid_v2"
                or "ltuid_v2" or "ltuid" or "ltmid_v2" or "ltoken_v2" or "ltoken" or "cookie_token_v2" or "cookie_token");
            var credential = MiyousheImporter.BuildCredential(new MiyousheImporter.Target("",
                string.Join("; ", permitted.Select(c => c.Name + "=" + c.Value))), "os");
            if (credential.AccountId.Length == 0 || (credential.CookieToken.Length == 0 && credential.LToken.Length == 0))
            { Status.Text = "还没有可验证的登录状态。请在 HoYoLAB 网页完成登录后重试。"; return; }
            Status.Text = "正在向 HoYoLAB 验证绑定角色…";
            await MiyousheService.BindOverseasAsync(_account, credential, _closed.Token);
            if (!_closed.IsCancellationRequested) DialogResult = true;
        }
        catch (Exception) when (_closed.IsCancellationRequested) { }
        catch (MiyousheRequestException ex) { Status.Text = ex.Message; }
        catch (IOException) { Status.Text = "验证或保存失败，请检查网络和本地存储后重试。"; }
        catch (Exception) { Status.Text = "绑定未完成，请确认官方页面已登录，然后重试。"; }
        finally { if (!_closed.IsCancellationRequested) Confirm.IsEnabled = true; }
    }
}
