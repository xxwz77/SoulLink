using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class SettingsPage
{
    private sealed record RemoteReviewReceipt(Uri Endpoint, string Token);
    private Uri? _testedRemoteEndpoint;
    private bool _remoteBusy;
    private bool _remoteSettingsActive;
    private bool _remoteApprovalNotice;
    private RemoteReviewReceipt? _remoteReviewReceipt;
    private IDisposable? _remoteReviewTicker;
    private CancellationTokenSource? _remoteReviewRequest;

    private void LoadRemoteSettings()
    {
        string endpoint = RemoteLink.State.Endpoint;
        if (RemoteEndpointBox.Text.Length == 0 && endpoint.Length > 0)
            RemoteEndpointBox.Text = endpoint.TrimEnd('/');
        UpdateRemoteSettings();
    }

    private void RemoteStateChanged()
    {
        if (Dispatcher.CheckAccess()) UpdateRemoteSettings();
        else Dispatcher.BeginInvoke(UpdateRemoteSettings);
    }

    private void RemoteAuthInput_Changed(object sender, RoutedEventArgs e)
    {
        if (RemoteLoginButton == null || RemoteRegisterButton == null || RemoteAccountStatus == null) return;
        bool endpointEdited = ReferenceEquals(sender, RemoteEndpointBox);
        if (!endpointEdited || (_remoteReviewReceipt is { } receipt && !IsRemoteEndpoint(receipt.Endpoint)))
        {
            bool hadApprovalNotice = _remoteApprovalNotice;
            ForgetRemoteReview();
            if (hadApprovalNotice) SetRemoteStatus("");
        }
        if (endpointEdited && _testedRemoteEndpoint != null && !IsRemoteEndpoint(_testedRemoteEndpoint))
        {
            _testedRemoteEndpoint = null;
            SetRemoteStatus("修改地址后请重新测试连接。");
        }
        else if (endpointEdited && _remoteApprovalNotice && _remoteReviewReceipt == null)
            SetRemoteStatus("");
        UpdateRemoteSettings();
    }

    private bool IsRemoteEndpoint(Uri endpoint)
    {
        try { return RemoteLink.ParseEndpoint(RemoteEndpointBox.Text) == endpoint; }
        catch (ArgumentException) { return false; }
    }

    private void UpdateRemoteSettings()
    {
        var state = RemoteLink.State;
        RemoteEndpointBox.IsReadOnly = _remoteBusy || state.SignedIn;
        RemoteSignInPanel.Visibility = state.SignedIn ? Visibility.Collapsed : Visibility.Visible;
        RemoteAccountPanel.Visibility = state.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        bool canSubmit = !_remoteBusy && !state.SignedIn && _testedRemoteEndpoint != null &&
            !string.IsNullOrWhiteSpace(RemoteUserBox.Text) && RemotePasswordBox.Password.Length > 0;
        RemoteLoginButton.IsEnabled = canSubmit;
        RemoteRegisterButton.IsEnabled = canSubmit;
        RemoteReviewButton.Visibility = _remoteReviewReceipt != null ? Visibility.Visible : Visibility.Collapsed;
        RemoteReviewButton.IsEnabled = !_remoteBusy && _remoteReviewRequest == null;
        RemoteUserBox.IsReadOnly = _remoteBusy;
        RemotePasswordBox.IsEnabled = !_remoteBusy;
        RemoteTestButton.IsEnabled = !_remoteBusy && !string.IsNullOrWhiteSpace(RemoteEndpointBox.Text);
        RemoteDevicesButton.IsEnabled = !_remoteBusy && state.SignedIn;
        RemoteLogoutButton.IsEnabled = !_remoteBusy && state.SignedIn;
        RemoteUsernameText.Text = state.Username;
        RemoteVipText.Text = state.TierLabel;
        RemoteVipText.ToolTip = state.Vip ? "已开通 " + state.TierLabel : "未开通 VIP";
        RemoteVipText.SetResourceReference(ForegroundProperty, state.Vip ? "AmberBrush" : "TextMuted");
        string connectionStatus = state.UpgradeMessage.Length > 0 ? state.UpgradeMessage : state.DeviceMessage;
        RemoteDeviceStatus.Visibility = state.SignedIn && connectionStatus.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RemoteDeviceStatus.Text = connectionStatus;
        RemoteDeviceStatus.SetResourceReference(ForegroundProperty, state.UpgradeMessage.Length > 0
            ? "AmberBrush" : state.DeviceOnline ? "MintBrush" : "TextMuted");
    }

    private async void RemoteTest_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteBusy) return;
        await RunRemoteActionAsync("正在测试 SoulLink 远程服务…", async () =>
        {
            _testedRemoteEndpoint = null;
            var endpoint = RemoteLink.ParseEndpoint(RemoteEndpointBox.Text);
            await RemoteLink.TestAsync(endpoint);
            RemoteLink.RememberEndpoint(endpoint);
            RemoteEndpointBox.Text = endpoint.AbsoluteUri.TrimEnd('/');
            _testedRemoteEndpoint = endpoint;
            SetRemoteStatus("连接成功", successful: true);
        });
    }

    private async void RemoteRegister_Click(object sender, RoutedEventArgs e) => await SubmitRemoteAuthAsync(register: true);
    private async void RemoteLogin_Click(object sender, RoutedEventArgs e) => await SubmitRemoteAuthAsync(register: false);

    private async Task SubmitRemoteAuthAsync(bool register)
    {
        if (_remoteBusy || _testedRemoteEndpoint == null) return;
        var endpoint = _testedRemoteEndpoint;
        var user = RemoteUserBox.Text.Trim();
        var password = RemotePasswordBox.Password;
        if (user.Length == 0 || password.Length == 0) return;
        await RunRemoteActionAsync(register ? "正在提交注册…" : "正在登录…", async () =>
        {
            RemoteLink.AccountReply result = register
                ? await RemoteLink.RegisterAsync(endpoint, user, password)
                : await RemoteLink.LoginAsync(endpoint, user, password);
            if ((register && result.Ok) || string.Equals(result.Status, "pending", StringComparison.OrdinalIgnoreCase))
            {
                ForgetRemoteReview();
                if (!string.IsNullOrWhiteSpace(result.ReviewToken))
                    _remoteReviewReceipt = new(endpoint, result.ReviewToken);
                SetRemoteStatus(register
                    ? "注册已提交。审核通过后可直接点击登录。"
                    : "账号正在等待管理员审核。审核通过后可直接重试登录。",
                    successful: register, approval: true);
            }
            else if (result.Ok)
            {
                ForgetRemoteReview();
                RemotePasswordBox.Clear();
                SetRemoteStatus("已登录", successful: true);
            }
            else
            {
                if (result.Status is "rejected" or "disabled") ForgetRemoteReview();
                SetRemoteStatus(result.Error ?? (register ? "注册失败。" : "登录失败。"), error: true);
            }
        });
    }

    public void OnPageActivated()
    {
        _remoteSettingsActive = true;
        SyncRemoteReviewPolling(refreshNow: true);
    }

    public void OnPageDeactivated()
    {
        _remoteSettingsActive = false;
        StopRemoteReviewPolling();
    }

    private void RemoteServerPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        SyncRemoteReviewPolling(refreshNow: true);

    private void SyncRemoteReviewPolling(bool refreshNow = false)
    {
        if (!_remoteSettingsActive || !RemoteServerPanel.IsVisible || _remoteBusy || _remoteReviewReceipt == null)
        {
            StopRemoteReviewPolling();
            return;
        }
        _remoteReviewTicker ??= TickHub.Register("RemoteAccountReview", 5, () => _ = RefreshRemoteReviewAsync());
        if (refreshNow) _ = RefreshRemoteReviewAsync();
    }

    private void StopRemoteReviewPolling()
    {
        _remoteReviewTicker?.Dispose();
        _remoteReviewTicker = null;
        var request = _remoteReviewRequest;
        _remoteReviewRequest = null;
        request?.Cancel();
    }

    private void ForgetRemoteReview()
    {
        _remoteReviewReceipt = null;
        StopRemoteReviewPolling();
    }

    private async void RemoteReview_Click(object sender, RoutedEventArgs e) => await RefreshRemoteReviewAsync(manual: true);

    private async Task RefreshRemoteReviewAsync(bool manual = false)
    {
        if (!_remoteSettingsActive || !RemoteServerPanel.IsVisible || _remoteBusy ||
            _remoteReviewReceipt is not { } receipt || _remoteReviewRequest != null)
            return;
        using var request = new CancellationTokenSource();
        _remoteReviewRequest = request;
        UpdateRemoteSettings();
        if (manual) SetRemoteStatus("正在刷新审核状态…", approval: true);
        try
        {
            var status = await RemoteLink.ReviewAsync(receipt.Endpoint, receipt.Token, request.Token);
            if (_remoteReviewRequest != request) return;
            if (status != RemoteLink.ReviewStatus.Pending) ForgetRemoteReview();
            switch (status)
            {
                case RemoteLink.ReviewStatus.Pending:
                    SetRemoteStatus("账号正在等待管理员审核。审核通过后可直接重试登录。", approval: true);
                    break;
                case RemoteLink.ReviewStatus.Approved:
                    SetRemoteStatus("审核已通过，可以直接点击登录。", successful: true, approval: true);
                    break;
                case RemoteLink.ReviewStatus.Disabled:
                    SetRemoteStatus("远程账号已停用。", error: true, approval: true);
                    break;
                case RemoteLink.ReviewStatus.Rejected:
                    SetRemoteStatus("注册申请未通过审核。", error: true, approval: true);
                    break;
                case RemoteLink.ReviewStatus.Expired:
                    SetRemoteStatus("审核查询已过期，可直接点击登录检查状态。", approval: true);
                    break;
            }
        }
        catch (Exception)
        {
            if (manual && _remoteReviewRequest == request)
                SetRemoteStatus("暂时无法刷新审核状态，可以直接重试登录。", error: true, approval: true);
        }
        finally
        {
            if (_remoteReviewRequest == request) _remoteReviewRequest = null;
            UpdateRemoteSettings();
        }
    }

    private async void RemoteLogout_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteBusy) return;
        await RunRemoteActionAsync("正在退出登录…", async () =>
        {
            await RemoteLink.LogOutAsync();
            SetRemoteStatus("已退出登录。");
        });
    }

    private void RemoteDevices_Click(object sender, RoutedEventArgs e)
    {
        if (!RemoteLink.State.SignedIn) return;
        new RemoteDevicesWindow { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private async Task RunRemoteActionAsync(string pending, Func<Task> action)
    {
        _remoteBusy = true;
        StopRemoteReviewPolling();
        SetRemoteStatus(pending);
        UpdateRemoteSettings();
        try { await action(); }
        catch (OperationCanceledException) { SetRemoteStatus("连接超时，请重试。", error: true); }
        catch (HttpRequestException) { SetRemoteStatus("无法连接远程服务，请检查地址和网络。", error: true); }
        catch (Exception error) { SetRemoteStatus(error.Message, error: true); }
        finally
        {
            _remoteBusy = false;
            UpdateRemoteSettings();
            SyncRemoteReviewPolling();
        }
    }

    private void SetRemoteStatus(string text, bool successful = false, bool error = false, bool approval = false)
    {
        _remoteApprovalNotice = approval;
        RemoteAccountStatus.Text = text;
        RemoteAccountStatus.SetResourceReference(ForegroundProperty, successful ? "MintBrush" : error ? "RoseBrush" : "TextMuted");
    }
}
