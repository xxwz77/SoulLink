using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private readonly ManualDevRdpPanel _manualDevRdp;
    private CancellationTokenSource? _soulLinkNativeAttempt;

    private static bool ShowManualRdpChoice(Account? account) => account!=null &&
        (App.IsMainUiQaFixture || SoulLinkRdpModule.IsHostIdentity(AppIdentity.Name) ||
         CloudUpdater.IsDevelopmentBuild);

    private static SoulLinkNativeTarget? ManualDevTarget(Account? account) =>
        ShowManualRdpChoice(account) && account != null && !string.IsNullOrWhiteSpace(account.RdpHost) &&
        AccountScope.IsAllowed(account) && !AccountScope.IsPrimaryUser(account)
            ? NativeDevTarget(account)
            : null;

    private const string ManualDevBlockedMessage=
        "该账号的原画面正在使用或连接中。请断开该画面后，再点击「打开画面」。";

    private readonly System.Collections.Generic.HashSet<string> _nativeAutoNotice=new(StringComparer.Ordinal);
    private void PublishManualRequiredForAuto(UserRow row)
    {
        RdpViewStatus.Set(row.Account.Id,new("native-manual"));
        if(_nativeAutoNotice.Add(row.Account.Id))
            LogBus.Warn("自动连接已跳过：" + row.Account.Caption,NativeStartupMessage(row.Account));
    }

    private void ShowManualBlockIfNeeded(UserRow? row,SoulLinkNativeTarget? target)
    {
        if(row?.Account.RdpBackend!=RdpClientBackend.SoulLink)return;
        if(row.Console is { IsConnected:true } or { IsRdpConnecting:true })
            _manualDevRdp.ShowUnavailable(ManualDevBlockedMessage);
        else if (!_isMainQaView && !App.IsNativeStartupQaFixture && _normalDevRdpEnrollment == null)
            _manualDevRdp.ShowUnavailable(NativeRdpUnavailableReason());
        else if(target!=null && OpensAutomatically(target.AccountId))
            _manualDevRdp.ShowUnavailable(NativeStartupMessage(row.Account));
    }

    private async Task OpenManualViewAsync(UserRow row)
    {
        string? failure = await TryOpenManualViewAsync(row, row.Account);
        if (failure != null && !RdpSessionOperation.IsDesktopExiting &&
            (row.Account.RdpBackend == RdpClientBackend.SoulLink
                ? !HasNativeTab(row) && !(_manualDevRdp.IsVisible && ReferenceEquals(_editing, row))
                : !_isMainQaView && !ReferenceEquals(_viewing, row)))
            Dialogs.Info(failure, "无法打开「" + row.Account.Caption + "」的画面");
    }

    private async Task<string?> TryOpenManualViewAsync(UserRow row, Account account)
    {
        if (RdpSessionOperation.IsDesktopExiting) return "应用正在退出。";
        if (AccountScope.IsPrimaryUser(account)) return "主会话无需连接 RDP。";
        if (!_rows.Contains(row) || !ReferenceEquals(row.Account, account) ||
            !App.Config.Accounts.Contains(account) || !AccountScope.IsAllowed(account))
            return "此用户的连接配置已移除或已不可用。";

        _rdpCommandAutoBlocks.TryRemove(account.Id, out _);
        try
        {
            if (account.RdpBackend == RdpClientBackend.SoulLink) return await OpenNativeTabAsync(row);
            if (!_isMainQaView)
            {
                LogRdpIntent(account, "manual", "submitted");
                var result = await ShowViewPageAsync(row);
                return result.ok ? null : result.reason;
            }
            const string qaMessage = "此窗口不启动其他客户端。请先选择 SoulLink RDP 手动验收。";
            _manualDevRdp.ShowUnavailable(qaMessage);
            return qaMessage;
        }
        catch (Exception ex)
        {
            const string message = "画面打开失败，请重试或查看应用日志。";
            ApplicationLog.Write("rdp-debug", $"[Console] stage=manual-open result=failed error={ex.GetType().Name}", account.UserName);
            if (ReferenceEquals(_viewing, row))
            {
                if (HasNativeTab(row)) _nativeTabs[account.Id].Surface.ShowUnavailable(message);
                else ShowBusyError(message);
            }
            return message;
        }
    }

    private ITrustedSoulLinkNativeSession? _soulLinkNativeSession;
    private Account? _soulLinkNativeViewAccount;

    // Set only by a reviewed first-party DEV composition with the owner's exact enrolled A3 ID.
    // Not registered by default, not set by config, a plugin, CLI, scheduling, or an app startup hook.
    private static SoulLinkRdpNativeRoute? SoulLinkNativeDevRoute { get; set; }

    private static bool InstallSoulLinkNativeDevRoute(string approvedAccountId, ITrustedSoulLinkNativeBackend backend)
    {
        if (SoulLinkNativeDevRoute != null || string.IsNullOrWhiteSpace(approvedAccountId) || backend == null)
            return false;
        SoulLinkNativeDevRoute = new(approvedAccountId, backend);
        return true;
    }

    private static SoulLinkNativeTarget NativeDevTarget(Account account) => new(account.Id, account.UserName,
        account.EffectiveRdpUserName, RdpSessionOperation.NormalizeHost(account.RdpHost), account.RdpPort,
        AccountScope.UsesLocalDelivery(account)) { CertificateFingerprint = account.RdpCertificateFingerprint };

    private void RefreshSoulLinkNativeEntry(Account? account)
    {
        if (_soulLinkNativeViewAccount != null && !ReferenceEquals(account, _soulLinkNativeViewAccount))
            StopSoulLinkNativePreview();
        bool eligible = account != null && !ShowManualRdpChoice(account) &&
            SoulLinkRdpNativeRoute.IsA3Profile(account.UserName) && AccountScope.UsesLocalDelivery(account);
        SoulLinkNativePanel.Visibility = eligible ? Visibility.Visible : Visibility.Collapsed;
        if (!eligible || _soulLinkNativeAttempt != null || _soulLinkNativeSession != null) return;
        var route = SoulLinkNativeDevRoute;
        var state = route?.Check(NativeDevTarget(account!)) ?? SoulLinkNativeStage.Unavailable;
        SoulLinkNativeInfo.Text = state == SoulLinkNativeStage.Ready
            ? "仅 A3。使用本 DEV 已保存的凭据，不会弹出登录提示，也不会换用其他 RDP 客户端。"
            : NativeDevMessage(state);
    }

    private async void BtnSoulLinkNativeA3_Click(object sender, RoutedEventArgs e)
    {
        var row = _editing;
        var route = SoulLinkNativeDevRoute;
        if (row == null || !SoulLinkRdpNativeRoute.IsA3Profile(row.Account.UserName)) return;
        if (_soulLinkNativeAttempt != null || _soulLinkNativeSession != null)
        {
            StopSoulLinkNativePreview();
            return;
        }
        if (route == null)
        {
            SoulLinkNativeInfo.Text = NativeDevMessage(SoulLinkNativeStage.Unavailable);
            return;
        }
        var account = row.Account;
        var request = NativeDevTarget(account);
        var gate = route.Check(request);
        if (gate != SoulLinkNativeStage.Ready)
        {
            SoulLinkNativeInfo.Text = NativeDevMessage(gate);
            return;
        }

        bool LegacyOccupied() => row.Console is { IsConnected: true } or { IsRdpConnecting: true };
        if (LegacyOccupied())
        {
            SoulLinkNativeInfo.Text = "A3 的现有画面正在使用；本次不会关闭或替换它。";
            return;
        }
        var attempt = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        _soulLinkNativeAttempt = attempt;
        var attemptToken = attempt.Token;
        _soulLinkNativeViewAccount = account;
        string credentialMarker = account.PasswordCipher; // in-memory protected blob stamp, never logged or passed to a backend
        var presentation = new ContentControl();
        SoulLinkNativePreview.Content = presentation;
        SoulLinkNativePreview.Visibility = Visibility.Visible;
        SoulLinkNativeA3Button.Content = "取消 A3 自研 RDP 测试";
        SoulLinkNativeInfo.Text = "正在验证 A3 自研连接…";

        bool StillCurrent()
        {
            bool CurrentOnUi() => !attempt.IsCancellationRequested && SoulLinkNativePanel.IsVisible &&
                ReferenceEquals(route, SoulLinkNativeDevRoute) && ReferenceEquals(_soulLinkNativeAttempt, attempt) &&
                ReferenceEquals(_editing, row) && ReferenceEquals(row.Account, account) &&
                AccountScope.Accounts().Any(a => ReferenceEquals(a, account)) &&
                account.PasswordCipher == credentialMarker && request == NativeDevTarget(account) && !LegacyOccupied();
            return Dispatcher.CheckAccess() ? CurrentOnUi()
                : Dispatcher.Invoke(CurrentOnUi, DispatcherPriority.Send, attemptToken, TimeSpan.FromSeconds(2));
        }

        try
        {
            var result = await route.OpenAsync(request, presentation, StillCurrent,
                () => ConfigStore.GetPassword(account), attemptToken);
            if (!ReferenceEquals(_soulLinkNativeAttempt, attempt) || attempt.IsCancellationRequested ||
                !ReferenceEquals(_editing, row) || !SoulLinkNativePanel.IsVisible)
            {
                if (result.Session != null) await SoulLinkRdpNativeRoute.RetireAsync(result.Session);
                if (ReferenceEquals(_soulLinkNativeAttempt, attempt))
                    SoulLinkNativeInfo.Text = NativeDevMessage(SoulLinkNativeStage.Cancelled);
                return;
            }
            SoulLinkNativeInfo.Text = NativeDevMessage(result.Stage);
            if (result.Stage == SoulLinkNativeStage.Ready && result.Session != null)
            {
                _soulLinkNativeSession = result.Session;
                attempt.CancelAfter(Timeout.Infinite);
                SoulLinkNativeA3Button.Content = "关闭 A3 自研 RDP 预览";
            }
        }
        finally
        {
            bool retained = ReferenceEquals(_soulLinkNativeAttempt, attempt) && _soulLinkNativeSession != null;
            if (!retained)
            {
                if (ReferenceEquals(_soulLinkNativeAttempt, attempt))
                {
                    _soulLinkNativeAttempt = null;
                    ResetSoulLinkNativeVisual();
                }
                attempt.Dispose();
            }
        }
    }

    private void SoulLinkNativePanel_VisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false && (_soulLinkNativeAttempt != null || _soulLinkNativeSession != null))
            StopSoulLinkNativePreview();
    }

    private void StopSoulLinkNativePreview()
    {
        var attempt = _soulLinkNativeAttempt;
        _soulLinkNativeAttempt = null;
        attempt?.Cancel();
        var owned = _soulLinkNativeSession;
        _soulLinkNativeSession = null;
        if (owned != null)
        {
            _ = SoulLinkRdpNativeRoute.RetireAsync(owned);
            attempt?.Dispose();
        }
        ResetSoulLinkNativeVisual();
        SoulLinkNativeInfo.Text = "A3 自研预览已关闭，不影响现有客户端或 Windows 登录。";
    }

    private void ResetSoulLinkNativeVisual()
    {
        _soulLinkNativeViewAccount = null;
        SoulLinkNativePreview.Content = null;
        SoulLinkNativePreview.Visibility = Visibility.Collapsed;
        SoulLinkNativeA3Button.Content = "SoulLink RDP（A3 测试）";
    }

    private static string NativeDevMessage(SoulLinkNativeStage stage) => stage switch
    {
        SoulLinkNativeStage.Ready => "已确认 A3 登录和首帧。",
        SoulLinkNativeStage.Activated => "RDP 已激活，但尚未核实 Windows 登录或首帧。",
        SoulLinkNativeStage.LoggedOn => "已核实 A3 登录，但未确认首帧。",
        SoulLinkNativeStage.OutOfScope => "本入口仅限已授权的本机 A3 和明确保存的环回地址。",
        SoulLinkNativeStage.CredentialUnavailable => "没有可用的 DEV 已保存凭据；未请求输入。",
        SoulLinkNativeStage.CredentialRejected => "DEV 已保存凭据未通过；未请求输入或切换客户端。",
        SoulLinkNativeStage.Stale => "A3 选择或授权已变更，未继续连接。",
        SoulLinkNativeStage.AlreadyAttempted => "本次 A3 授权尝试已使用，不会自动重试。",
        SoulLinkNativeStage.Cancelled => "A3 自研连接已取消。",
        _ => "SoulLink RDP 暂不可用：缺少经验证的 A3 登录和首帧组件。未使用保存的凭据，没有切换客户端。"
    };
}
