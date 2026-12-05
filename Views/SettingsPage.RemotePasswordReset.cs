using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class SettingsPage
{
    private string? _remotePasswordReset;

    private static bool IsEmailVerificationCode(string code) => code.Length == 6 && code.All(char.IsAsciiDigit);

    private bool CheckNewPassword(string value, string confirm, PasswordBox valueInput, PasswordBox confirmInput)
    {
        if (value.Length is < 8 or > 128)
        {
            SetRemoteStatus("新密码需为 8–128 个字符。", error: true);
            valueInput.Focus();
            return false;
        }
        if (value != confirm)
        {
            SetRemoteStatus("两次输入的新密码不一致。", error: true);
            confirmInput.Focus();
            return false;
        }
        return true;
    }

    private void UpdateRemotePasswordReset(bool available)
    {
        if (RemotePasswordResetSubmit == null) return;
        RemoteForgotPasswordButton.IsEnabled = available;
        RemotePasswordResetEmail.IsReadOnly = _remoteBusy;
        RemotePasswordResetCode.IsReadOnly = _remoteBusy;
        RemotePasswordResetValue.IsEnabled = !_remoteBusy;
        RemotePasswordResetConfirm.IsEnabled = !_remoteBusy;
        RemotePasswordResetSendCode.IsEnabled = available && !string.IsNullOrWhiteSpace(RemotePasswordResetEmail.Text);
        RemotePasswordResetSubmit.IsEnabled = available && _remotePasswordReset != null &&
            IsEmailVerificationCode(RemotePasswordResetCode.Text) &&
            RemotePasswordResetValue.Password.Length != 0 && RemotePasswordResetConfirm.Password.Length != 0;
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
            return;
        }
        RemoteRegistrationPanel.Visibility = Visibility.Collapsed;
        ClearRemoteRegistration();
        RemotePasswordResetPanel.Visibility = Visibility.Visible;
        RemotePasswordResetEmail.Focus();
    }

    private void RemotePasswordResetInput_Changed(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, RemotePasswordResetEmail))
        {
            _remotePasswordReset = null;
            RemotePasswordResetCode?.Clear();
        }
        if (RemotePasswordResetSubmit != null)
            UpdateRemotePasswordReset(!_remoteBusy && _testedRemoteEndpoint != null && !RemoteLink.State.SignedIn);
    }

    private async void RemotePasswordResetSendCode_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteBusy || _testedRemoteEndpoint is not { } endpoint || RemoteLink.State.SignedIn) return;
        string email = RemotePasswordResetEmail.Text.Trim();
        await RunRemoteActionAsync("正在申请重置验证码…", async () =>
        {
            var challenge = await RemoteLink.SendPasswordResetCodeAsync(endpoint, email);
            RemotePasswordResetCode.Clear();
            _remotePasswordReset = challenge;
            SetRemoteStatus("若邮箱已绑定且账号可用，验证码会发送到该邮箱。", successful: true);
        });
        if (_remotePasswordReset != null) RemotePasswordResetCode.Focus();
    }

    private async void RemotePasswordResetSubmit_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteBusy || _testedRemoteEndpoint is not { } endpoint ||
            _remotePasswordReset is not { } challenge || RemoteLink.State.SignedIn) return;
        string password = RemotePasswordResetValue.Password;
        if (!CheckNewPassword(password, RemotePasswordResetConfirm.Password, RemotePasswordResetValue,
            RemotePasswordResetConfirm)) return;
        await RunRemoteActionAsync("正在重置密码…", async () =>
        {
            var result = await RemoteLink.ResetPasswordAsync(endpoint, challenge, RemotePasswordResetCode.Text.Trim(), password);
            if (!result.Ok)
            {
                SetRemoteStatus(result.Error ?? "重置失败。", error: true);
                return;
            }
            CloseRemotePasswordReset();
            RemotePasswordBox.Clear();
            SetRemoteStatus("密码已重置，请用新密码登录。", successful: true);
        });
        if (RemotePasswordResetPanel.Visibility != Visibility.Visible) RemotePasswordBox.Focus();
    }
}
