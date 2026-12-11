using System.Windows;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    internal void RefreshAccountAutoConnectCheck()
    {
        var account=_showGeneralSettings?null:_editing?.Account;
        bool native=account?.RdpBackend==RdpClientBackend.SoulLink;
        AccountAutoConnectCheck.IsEnabled=account!=null;
        AccountAutoConnectCheck.IsChecked=account!=null && StartupRdpStatus.DisplaySelected(
            OpensAutomatically(account.Id),native,native && HasSavedNativeStartupTrust(account));
        AccountAutoConnectCheck.ToolTip=native?NativeStartupMessage(account!):null;
    }

    private async void AccountAutoConnectCheck_Click(object sender,RoutedEventArgs e)
    {
        if(_loadingConfig || _showGeneralSettings || _editing is not {} row || MainWindowRef is not {} window)return;
        bool selected=AccountAutoConnectCheck.IsChecked==true;
        if(selected && row.Account.RdpBackend==RdpClientBackend.SoulLink && !SaveNativeLoginEditsIfNeeded(row))
        {
            RefreshAccountAutoConnectCheck();
            return;
        }
        var result=await window.SettingsView.ChangeAutoConnectIntentAsync(row.Account.Id,selected);
        if(!ReferenceEquals(_editing,row) || !selected || result==null || result==NativeAuthorizationResult.Ready)return;
        CfgSub.Text=result==NativeAuthorizationResult.PeerChanged
            ?"RDP 连接信息已变化。请先打开画面核验，再勾选启动后自动连接。"
            :"暂未启用启动后自动连接。请检查该账号的连接设置。";
    }

    private string NativeStartupMessage(Account account)
    {
        if (ManualAgentMode.Enabled)
            return "手动代理模式开启，本账号不执行自动连接。不会切换其他客户端。";
        if (_normalDevRdpEnrollment==null || ManualDevTarget(account) is not {} raw || ExactNativeTabTarget(raw)==null)
            return "此账号当前没有可用的 SoulLink RDP 后台连接。不会切换其他客户端。";
        if (!OpensAutomatically(account.Id))
            return "本账号未开启自动连接。可勾选「启动后自动连接」。";
        bool saved=HasSavedNativeStartupTrust(account);
        return ExplainNativeStartupDecision(account,saved) ?? (saved
            ? "本账号已启用启动后自动连接。"
            : "本账号未启用后台自动连接。可勾选「启动后自动连接」。");
    }

    private void RefreshNativeAccountVideoSettings(Account? account)
    {
        bool native = account?.RdpBackend==RdpClientBackend.SoulLink;
        NativeRdpFingerprintPanel.Visibility = _supportsConfiguredRdpTargets && native ? Visibility.Visible : Visibility.Collapsed;
        RdpDepthLabel.Text=native?"色彩格式":"色深";
        DepthCombo.Visibility=native?Visibility.Collapsed:Visibility.Visible;
        NativeDepthFormat.Visibility=native?Visibility.Visible:Visibility.Collapsed;
        NativeVideoOptionsHint.Visibility=native?Visibility.Visible:Visibility.Collapsed;
        NativeGraphicsSettings.Visibility=native?Visibility.Visible:Visibility.Collapsed;
        if (!native) return;
        NativeConnectionInfoCheck.IsChecked = account?.RdpHideConnectionInfo != true;
        bool scoped = account!=null && ManualDevTarget(account) is {} raw && ExactNativeTabTarget(raw)!=null &&
            (_normalDevRdpEnrollment!=null || App.IsMainUiQaFixture);
        NativeDepthFormat.Text=scoped?"兼容 CPU：远端 24 位 · 本地 32 位 BGRA":"当前账号未核实可用后端";
        NativeGraphicsHelp.Text=RefreshNativeGraphicsChoices(account!,scoped);
        NativeVideoOptionsHint.Text="窗口比远端画面小时，等比显示需要缩小；选「原大小」可按屏幕像素 1:1 查看，超出部分可滚动。";
    }

    private void NativeConnectionInfo_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_loadingConfig || _editing?.Account is not { RdpBackend: RdpClientBackend.SoulLink } account) return;
        account.RdpHideConnectionInfo = NativeConnectionInfoCheck.IsChecked != true;
        ConfigStore.Save(App.Config);
        if (_nativeTabs.TryGetValue(account.Id, out var tab) && OwnsNativeTab(tab))
            tab.Live?.RefreshConnectionInfo();
        UpdateTileChrome();
    }

}
