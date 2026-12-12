using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class SettingsPage
{
    private sealed record RemoteReviewReceipt(Uri Endpoint, string Token);
    private Uri? _testedRemoteEndpoint;
    private bool _remoteBusy;
    private bool _remoteSettingsActive;
    private bool _remoteApprovalNotice;
    private FrameworkElement? _remoteStatusForm;
    private bool _remoteStatusError;
    private string? _remoteComputerAliasError;
    private RemoteReviewReceipt? _remoteReviewReceipt;
    private RemoteLink.RegistrationReceipt? _remoteRegistration;
    private readonly DesktopPageRefresh _remoteReviewTicker = new("RemoteAccountReview", 5);
    private CancellationTokenSource? _remoteReviewRequest;

    private void LoadRemoteSettings()
    {
        string endpoint = RemoteLink.State.Endpoint;
        if (RemoteEndpointBox.Text.Length == 0 && endpoint.Length > 0)
            RemoteEndpointBox.Text = endpoint.TrimEnd('/');
        RemoteComputerAliasBox.MaxLength = RemoteLink.ComputerAliasMaxLength;
        RemoteComputerAliasBox.Text = RemoteLink.ComputerAliasSettings.Alias;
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
        if (ReferenceEquals(sender, RemoteUserBox))
        {
            ClearRemoteFormStatus(RemoteRegistrationPanel, includeSuccess: true);
            ClearRemoteRegistration();
        }
        else if (ReferenceEquals(sender, RemotePasswordBox))
            ClearRemoteFormStatus(RemoteRegistrationPanel);
        if (!endpointEdited || (_remoteReviewReceipt is { } receipt && !IsRemoteEndpoint(receipt.Endpoint)))
        {
            bool hadApprovalNotice = _remoteApprovalNotice;
            ForgetRemoteReview();
            if (hadApprovalNotice) SetRemoteStatus("");
        }
        if (endpointEdited && _testedRemoteEndpoint != null && !IsRemoteEndpoint(_testedRemoteEndpoint))
        {
            _testedRemoteEndpoint = null;
            ClearRemoteRegistration();
            CloseRemotePasswordReset();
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
        UpdateRemoteEmailBinding(state.SignedIn);
        bool canSubmit = !_remoteBusy && !state.SignedIn && _testedRemoteEndpoint != null &&
            !string.IsNullOrWhiteSpace(RemoteUserBox.Text) && RemotePasswordBox.Password.Length > 0;
        RemoteLoginButton.IsEnabled = canSubmit;
        bool canRegister = !_remoteBusy && !state.SignedIn && _testedRemoteEndpoint != null;
        RemoteRegisterButton.IsEnabled = canRegister;
        UpdateRemotePasswordReset(canRegister);
        UpdateRemoteRegistration(canRegister);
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
        UpdateRemoteComputerAliasStatus();
    }

    private void RemoteComputerAliasSave_Click(object sender, RoutedEventArgs e)
    {
        _remoteComputerAliasError = null;
        try
        {
            RemoteLink.SaveComputerAlias(RemoteComputerAliasBox.Text);
            RemoteComputerAliasBox.Text = RemoteLink.ComputerAliasSettings.Alias;
        }
        catch (ArgumentException error) { _remoteComputerAliasError = error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _remoteComputerAliasError = "无法保存电脑别名。请检查 SoulLink 数据目录的写入权限。";
        }
        UpdateRemoteComputerAliasStatus();
    }

    private void UpdateRemoteComputerAliasStatus()
    {
        if (RemoteComputerAliasStatus == null) return;
        var (_, name, status) = RemoteLink.ComputerAliasSettings;
        RemoteComputerAliasStatus.Text = _remoteComputerAliasError ?? (status switch
        {
            RemoteLink.ComputerAliasStatus.Synced => $"设备列表显示为「{name}」。",
            RemoteLink.ComputerAliasStatus.Syncing => "已保存，正在同步到设备列表…",
            RemoteLink.ComputerAliasStatus.Retry => "已保存。远程同步待重试。",
            RemoteLink.ComputerAliasStatus.Unsupported => "已保存。当前服务暂不支持即时同步，下次绑定时更新。",
            _ => "连接后同步到设备列表。"
        });
        RemoteComputerAliasStatus.SetResourceReference(ForegroundProperty, _remoteComputerAliasError == null ? "TextMuted" : "RoseBrush");
    }

    private void RemoteComputerAliasChanged()
    {
        if (Dispatcher.CheckAccess()) UpdateRemoteComputerAliasStatus();
        else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(UpdateRemoteComputerAliasStatus);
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

    private void RemoteRegister_Click(object sender, RoutedEventArgs e)
    {
        bool open = RemoteRegistrationPanel.Visibility != Visibility.Visible;
        if (open && RemotePasswordResetPanel.Visibility == Visibility.Visible)
        {
            CloseRemotePasswordReset();
            SetRemoteStatus("");
        }
        RemoteRegistrationPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (!open)
        {
            ClearRemoteFormStatus(RemoteRegistrationPanel, includeSuccess: true);
            ClearRemoteRegistration();
        }
        UpdateRemoteSettings();
        if (!open) return;
        if (RemoteAccountInput.UsernameError(RemoteUserBox.Text) != null) RemoteUserBox.Focus();
        else if (RemoteAccountInput.PasswordError(RemotePasswordBox.Password) != null) RemotePasswordBox.Focus();
        else RemoteEmailBox.Focus();
    }

    private void UpdateRemoteRegistration(bool available)
    {
        if (RemoteSubmitRegistrationButton == null) return;
        bool open = RemoteRegistrationPanel.Visibility == Visibility.Visible;
        string username = RemoteUserBox.Text;
        string password = RemotePasswordBox.Password;
        string email = RemoteEmailBox.Text;
        string code = RemoteCodeBox.Text;
        string? userError = open ? RemoteAccountInput.UsernameError(username) : null;
        string? passwordError = open ? RemoteAccountInput.PasswordError(password) : null;
        string? emailError = open ? RemoteAccountInput.EmailError(email) : null;
        string? codeError = open ? RemoteAccountInput.CodeError(code) : null;
        SetRemoteFieldFeedback(RemoteRegistrationUsernameFeedback, RemoteUserBox, userError, username.Length > 0,
            open ? RemoteAccountInput.UsernameHint : null);
        SetRemoteFieldFeedback(RemoteRegistrationPasswordFeedback, RemotePasswordBox, passwordError, password.Length > 0,
            open ? RemoteAccountInput.PasswordHint : null);
        SetRemoteFieldFeedback(RemoteRegistrationEmailFeedback, RemoteEmailBox, emailError, email.Length > 0);
        SetRemoteFieldFeedback(RemoteRegistrationCodeFeedback, RemoteCodeBox, codeError, code.Length > 0,
            open ? (_remoteRegistration == null ? RemoteAccountInput.RequestCodeHint : RemoteAccountInput.CodeHint) : null);
        RemoteEmailBox.IsReadOnly = _remoteBusy;
        RemoteCodeBox.IsReadOnly = _remoteBusy;
        RemoteSendCodeButton.IsEnabled = open && available && userError == null && emailError == null;
        RemoteSubmitRegistrationButton.IsEnabled = RemoteSendCodeButton.IsEnabled &&
            _remoteRegistration != null && passwordError == null && codeError == null;
    }

    private void RemoteRegistrationInput_Changed(object sender, RoutedEventArgs e)
    {
        bool emailEdited = ReferenceEquals(sender, RemoteEmailBox);
        ClearRemoteFormStatus(RemoteRegistrationPanel, includeSuccess: emailEdited);
        if (emailEdited) ClearRemoteRegistration();
        UpdateRemoteRegistration(!_remoteBusy && _testedRemoteEndpoint != null && !RemoteLink.State.SignedIn);
    }

    private void ClearRemoteRegistration()
    {
        _remoteRegistration = null;
        RemoteCodeBox?.Clear();
    }

    private async void RemoteSendCode_Click(object sender, RoutedEventArgs e)
    {
        if (!RemoteSendCodeButton.IsEnabled || _testedRemoteEndpoint is not { } endpoint) return;
        bool sent = false;
        await RunRemoteActionAsync("正在发送邮箱验证码…", async () =>
        {
            var receipt = await RemoteLink.SendRegistrationCodeAsync(endpoint, RemoteUserBox.Text.Trim(),
                RemoteEmailBox.Text.Trim());
            RemoteCodeBox.Clear();
            _remoteRegistration = receipt;
            sent = true;
            SetRemoteStatus("验证码已发送，10 分钟内有效。", successful: true, form: RemoteRegistrationPanel);
        }, RemoteRegistrationPanel);
        if (sent) RemoteCodeBox.Focus();
    }

    private async void RemoteSubmitRegistration_Click(object sender, RoutedEventArgs e)
    {
        if (!RemoteSubmitRegistrationButton.IsEnabled || _testedRemoteEndpoint is not { } endpoint ||
            _remoteRegistration is not { } receipt)
            return;
        string user = RemoteUserBox.Text.Trim();
        string password = RemotePasswordBox.Password;
        string code = RemoteCodeBox.Text.Trim();
        await RunRemoteActionAsync("正在注册…", async () =>
        {
            var result = await RemoteLink.RegisterAsync(endpoint, user, password, code, receipt);
            if (!result.Ok)
            {
                SetRemoteStatus(result.Error ?? "注册失败。", error: true, form: RemoteRegistrationPanel);
                return;
            }
            ClearRemoteRegistration();
            RemoteEmailBox.Clear();
            RemoteRegistrationPanel.Visibility = Visibility.Collapsed;
            SetRemoteStatus("注册成功，已开通 VIP 和串流远控。现在可以登录。", successful: true);
        }, RemoteRegistrationPanel);
        if (RemoteRegistrationPanel.Visibility != Visibility.Visible) RemoteLoginButton.Focus();
    }

    private async void RemoteLogin_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteBusy || _testedRemoteEndpoint == null) return;
        var endpoint = _testedRemoteEndpoint;
        var user = RemoteUserBox.Text.Trim();
        var password = RemotePasswordBox.Password;
        if (user.Length == 0 || password.Length == 0) return;
        await RunRemoteActionAsync("正在登录…", async () =>
        {
            var result = await RemoteLink.LoginAsync(endpoint, user, password);
            if (string.Equals(result.Status, "pending", StringComparison.OrdinalIgnoreCase))
            {
                ForgetRemoteReview();
                if (!string.IsNullOrWhiteSpace(result.ReviewToken))
                    _remoteReviewReceipt = new(endpoint, result.ReviewToken);
                SetRemoteStatus("账号正在等待管理员审核。审核通过后可直接重试登录。", approval: true);
            }
            else if (result.Ok)
            {
                ForgetRemoteReview();
                ClearRemoteRegistration();
                RemoteEmailBox.Clear();
                RemoteRegistrationPanel.Visibility = Visibility.Collapsed;
                CloseRemotePasswordReset();
                RemotePasswordBox.Clear();
                SetRemoteStatus("已登录", successful: true);
            }
            else
            {
                if (result.Status is "rejected" or "disabled") ForgetRemoteReview();
                SetRemoteStatus(result.Error ?? "登录失败。", error: true);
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

    private void RemoteServerPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (RemoteServerPanel.IsVisible)
        {
            RemoteLink.ComputerAliasChanged += RemoteComputerAliasChanged;
            UpdateRemoteComputerAliasStatus();
        }
        else RemoteLink.ComputerAliasChanged -= RemoteComputerAliasChanged;
        SyncRemoteReviewPolling(refreshNow: true);
    }

    private void SyncRemoteReviewPolling(bool refreshNow = false)
        => SetReviewDisplay(DesktopPageRefresh.For(Window.GetWindow(this)), refreshNow);

    internal void SetReviewDisplay(DesktopDisplay display, bool refreshNow = false)
    {
        if (display == DesktopDisplay.Hidden || !_remoteSettingsActive || !RemoteServerPanel.IsVisible ||
            _remoteBusy || _remoteReviewReceipt == null)
        {
            StopRemoteReviewPolling();
            return;
        }
        if (_remoteReviewTicker.Update(display, RefreshReviewDisplay) || refreshNow) RefreshReviewDisplay();
    }

    private void RefreshReviewDisplay() => _ = RefreshRemoteReviewAsync();

    private void StopRemoteReviewPolling()
    {
        _remoteReviewTicker.Update(DesktopDisplay.Hidden, RefreshReviewDisplay);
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

    private async Task RunRemoteActionAsync(string pending, Func<Task> action, FrameworkElement? form = null)
    {
        _remoteBusy = true;
        StopRemoteReviewPolling();
        SetRemoteStatus(pending, form: form);
        UpdateRemoteSettings();
        try { await action(); }
        catch (OperationCanceledException) { SetRemoteStatus("连接超时，请重试。", error: true, form: form); }
        catch (HttpRequestException) { SetRemoteStatus("无法连接远程服务，请检查地址和网络。", error: true, form: form); }
        catch (Exception error) { SetRemoteStatus(error.Message, error: true, form: form); }
        finally
        {
            _remoteBusy = false;
            UpdateRemoteSettings();
            SyncRemoteReviewPolling();
        }
    }

    private void SetRemoteStatus(string text, bool successful = false, bool error = false, bool approval = false,
        FrameworkElement? form = null)
    {
        _remoteApprovalNotice = approval;
        _remoteStatusForm = form;
        _remoteStatusError = error;
        RemoteAccountStatus.Text = text;
        RemoteAccountStatus.SetResourceReference(ForegroundProperty, successful ? "MintBrush" : error ? "RoseBrush" : "TextMuted");
    }

    private void ClearRemoteFormStatus(FrameworkElement? form, bool includeSuccess = false)
    {
        if (!_remoteBusy && form != null && _remoteStatusForm == form && (includeSuccess || _remoteStatusError))
            SetRemoteStatus("");
    }

    private static void SetRemoteFieldFeedback(TextBlock feedback, Control input, string? error, bool entered,
        string? hint = null)
    {
        bool showError = entered && error != null;
        string text = (showError ? error : hint) ?? "";
        feedback.SetResourceReference(ForegroundProperty, showError ? "RoseBrush" : "TextMuted");
        if (feedback.Text == text) return;
        feedback.Text = text;
        feedback.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(input, text);
        if (feedback.IsVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            UIElementAutomationPeer.CreatePeerForElement(feedback)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
