using System.Windows;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class SettingsPage
{
    private string? _remotePasswordReset;

    private void UpdateRemotePasswordReset(bool available)
    {
        if (RemotePasswordResetSubmit == null) return;
        RemoteForgotPasswordButton.IsEnabled = available;
        RemotePasswordResetEmail.IsReadOnly = _remoteBusy;
        RemotePasswordResetCode.IsReadOnly = _remoteBusy;
        RemotePasswordResetValue.IsEnabled = !_remoteBusy;
        RemotePasswordResetConfirm.IsEnabled = !_remoteBusy;
        bool open = RemotePasswordResetPanel.Visibility == Visibility.Visible;
        string email = RemotePasswordResetEmail.Text;
        string code = RemotePasswordResetCode.Text;
        string password = RemotePasswordResetValue.Password;
        string confirmation = RemotePasswordResetConfirm.Password;
        string? emailError = open ? RemoteAccountInput.EmailError(email) : null;
        string? codeError = open ? RemoteAccountInput.CodeError(code) : null;
        string? passwordError = open ? RemoteAccountInput.PasswordError(password) : null;
        string? confirmationError = open ? RemoteAccountInput.ConfirmPasswordError(password, confirmation) : null;
        SetRemoteFieldFeedback(RemotePasswordResetEmailFeedback, RemotePasswordResetEmail, emailError, email.Length > 0);
        SetRemoteFieldFeedback(RemotePasswordResetCodeFeedback, RemotePasswordResetCode, codeError, code.Length > 0,
            open ? (_remotePasswordReset == null ? RemoteAccountInput.RequestCodeHint : RemoteAccountInput.CodeHint) : null);
        SetRemoteFieldFeedback(RemotePasswordResetValueFeedback, RemotePasswordResetValue, passwordError, password.Length > 0,
            open ? RemoteAccountInput.PasswordHint : null);
        SetRemoteFieldFeedback(RemotePasswordResetConfirmFeedback, RemotePasswordResetConfirm, confirmationError,
            confirmation.Length > 0);
        RemotePasswordResetSendCode.IsEnabled = open && available && emailError == null;
        RemotePasswordResetSubmit.IsEnabled = RemotePasswordResetSendCode.IsEnabled && _remotePasswordReset != null &&
            codeError == null && passwordError == null && confirmationError == null;
    }

    private void CloseRemotePasswordReset()
    {
        if (RemotePasswordResetSubmit == null) return;
        RemotePasswordResetPanel.Visibility = Visibility.Collapsed;
        _remotePasswordReset = null;
        RemotePasswordResetCode.Clear();
        RemotePasswordResetEmail.Clear();
        RemotePasswordResetValue.Clear();
        RemotePasswordResetConfirm.Clear();
    }

    private void RemoteForgotPassword_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteBusy || _testedRemoteEndpoint == null || RemoteLink.State.SignedIn) return;
        SetRemoteStatus("");
        if (RemotePasswordResetPanel.Visibility == Visibility.Visible)
        {
            CloseRemotePasswordReset();
            UpdateRemoteSettings();
            return;
        }
        RemoteRegistrationPanel.Visibility = Visibility.Collapsed;
        ClearRemoteRegistration();
        RemotePasswordResetPanel.Visibility = Visibility.Visible;
        UpdateRemoteSettings();
        RemotePasswordResetEmail.Focus();
    }

    private void RemotePasswordResetInput_Changed(object sender, RoutedEventArgs e)
    {
        bool emailEdited = ReferenceEquals(sender, RemotePasswordResetEmail);
        ClearRemoteFormStatus(RemotePasswordResetPanel, includeSuccess: emailEdited);
        if (emailEdited)
        {
            _remotePasswordReset = null;
            RemotePasswordResetCode?.Clear();
        }
        UpdateRemotePasswordReset(!_remoteBusy && _testedRemoteEndpoint != null && !RemoteLink.State.SignedIn);
    }

    private async void RemotePasswordResetSendCode_Click(object sender, RoutedEventArgs e)
    {
        if (!RemotePasswordResetSendCode.IsEnabled || _testedRemoteEndpoint is not { } endpoint) return;
        string email = RemotePasswordResetEmail.Text.Trim();
        bool sent = false;
        await RunRemoteActionAsync("正在申请重置验证码…", async () =>
        {
            var challenge = await RemoteLink.SendPasswordResetCodeAsync(endpoint, email);
            RemotePasswordResetCode.Clear();
            _remotePasswordReset = challenge;
            sent = true;
            SetRemoteStatus("若邮箱已绑定且账号可用，验证码会发送到该邮箱。", successful: true, form: RemotePasswordResetPanel);
        }, RemotePasswordResetPanel);
        if (sent) RemotePasswordResetCode.Focus();
    }

    private async void RemotePasswordResetSubmit_Click(object sender, RoutedEventArgs e)
    {
        if (!RemotePasswordResetSubmit.IsEnabled || _testedRemoteEndpoint is not { } endpoint ||
            _remotePasswordReset is not { } challenge) return;
        string password = RemotePasswordResetValue.Password;
        await RunRemoteActionAsync("正在重置密码…", async () =>
        {
            var result = await RemoteLink.ResetPasswordAsync(endpoint, challenge, RemotePasswordResetCode.Text.Trim(), password);
            if (!result.Ok)
            {
                SetRemoteStatus(result.Error ?? "重置失败。", error: true, form: RemotePasswordResetPanel);
                return;
            }
            CloseRemotePasswordReset();
            RemotePasswordBox.Clear();
            SetRemoteStatus("密码已重置，请用新密码登录。", successful: true);
        }, RemotePasswordResetPanel);
        if (RemotePasswordResetPanel.Visibility != Visibility.Visible) RemotePasswordBox.Focus();
    }
}
