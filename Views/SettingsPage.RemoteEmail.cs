using System.Windows;
using System.Windows.Controls;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class SettingsPage
{
    private string? _remoteEmailBinding;
    private bool _remoteEmailBound;
    private RemoteLink.CredentialChange RemoteCredentialChange => RemoteCredentialAction.SelectedIndex == 1
        ? RemoteLink.CredentialChange.Password : RemoteLink.CredentialChange.Username;

    private void UpdateRemoteEmailBinding(bool signedIn)
    {
        if (RemoteBindingSubmitButton == null) return;
        if (!signedIn && RemoteEmailBindingPanel.Visibility == Visibility.Visible)
            CloseRemoteEmailBinding();
        var change = RemoteCredentialChange;
        RemoteEmailBindingButton.IsEnabled = signedIn && !_remoteBusy;
        RemoteBindingAddressFields.Visibility = _remoteEmailBound ? Visibility.Collapsed : Visibility.Visible;
        RemoteCredentialOptions.Visibility = _remoteEmailBound ? Visibility.Visible : Visibility.Collapsed;
        RemoteCredentialUsernameFields.Visibility = _remoteEmailBound && change == RemoteLink.CredentialChange.Username
            ? Visibility.Visible : Visibility.Collapsed;
        RemoteCredentialPasswordFields.Visibility = _remoteEmailBound && change == RemoteLink.CredentialChange.Password
            ? Visibility.Visible : Visibility.Collapsed;
        RemoteCredentialAction.IsEnabled = !_remoteBusy;
        RemoteBindingAddress.IsReadOnly = _remoteBusy;
        RemoteBindingPassword.IsEnabled = !_remoteBusy;
        RemoteBindingCode.IsReadOnly = _remoteBusy;
        RemoteCredentialUsername.IsReadOnly = _remoteBusy;
        RemoteCredentialPassword.IsEnabled = !_remoteBusy;
        RemoteCredentialPasswordConfirm.IsEnabled = !_remoteBusy;
        bool open = RemoteEmailBindingPanel.Visibility == Visibility.Visible;
        bool editingUsername = open && _remoteEmailBound && change == RemoteLink.CredentialChange.Username;
        bool editingPassword = open && _remoteEmailBound && change == RemoteLink.CredentialChange.Password;
        string email = RemoteBindingAddress.Text;
        string username = RemoteCredentialUsername.Text;
        string password = RemoteCredentialPassword.Password;
        string confirmation = RemoteCredentialPasswordConfirm.Password;
        string code = RemoteBindingCode.Text;
        string? emailError = open && !_remoteEmailBound ? RemoteAccountInput.EmailError(email) : null;
        string? usernameError = editingUsername ? RemoteAccountInput.UsernameError(username) : null;
        string? passwordError = editingPassword ? RemoteAccountInput.PasswordError(password) : null;
        string? confirmationError = editingPassword ? RemoteAccountInput.ConfirmPasswordError(password, confirmation) : null;
        string? codeError = open ? RemoteAccountInput.CodeError(code) : null;
        SetRemoteFieldFeedback(RemoteBindingAddressFeedback, RemoteBindingAddress, emailError, email.Length > 0);
        SetRemoteFieldFeedback(RemoteCredentialUsernameFeedback, RemoteCredentialUsername, usernameError,
            username.Length > 0, editingUsername ? RemoteAccountInput.UsernameHint : null);
        SetRemoteFieldFeedback(RemoteCredentialPasswordFeedback, RemoteCredentialPassword, passwordError,
            password.Length > 0, editingPassword ? RemoteAccountInput.PasswordHint : null);
        SetRemoteFieldFeedback(RemoteCredentialPasswordConfirmFeedback, RemoteCredentialPasswordConfirm, confirmationError,
            confirmation.Length > 0);
        SetRemoteFieldFeedback(RemoteBindingCodeFeedback, RemoteBindingCode, codeError, code.Length > 0,
            open ? (_remoteEmailBinding == null ? "请输入当前密码并发送验证码。" : RemoteAccountInput.CodeHint) : null);
        bool available = open && signedIn && !_remoteBusy;
        RemoteBindingSendCodeButton.IsEnabled = available && RemoteBindingPassword.Password.Length > 0 && emailError == null;
        RemoteBindingSubmitButton.IsEnabled = available && _remoteEmailBinding != null && codeError == null &&
            emailError == null && usernameError == null && passwordError == null && confirmationError == null;
        RemoteBindingSubmitButton.Content = !_remoteEmailBound ? "确认绑定"
            : change == RemoteLink.CredentialChange.Username ? "保存用户名" : "修改密码";
    }

    private void CloseRemoteEmailBinding()
    {
        RemoteEmailBindingPanel.Visibility = Visibility.Collapsed;
        _remoteEmailBound = false;
        ClearRemoteCredentialInputs();
        RemoteBindingAddress.Clear();
        RemoteCredentialEmail.Text = "";
    }

    private void ClearRemoteCredentialInputs()
    {
        _remoteEmailBinding = null;
        RemoteBindingCode.Clear();
        RemoteBindingPassword.Clear();
        RemoteCredentialUsername.Clear();
        RemoteCredentialPassword.Clear();
        RemoteCredentialPasswordConfirm.Clear();
    }

    private async void RemoteEmailBinding_Click(object sender, RoutedEventArgs e)
    {
        if (_remoteBusy || !RemoteLink.State.SignedIn) return;
        if (RemoteEmailBindingPanel.Visibility == Visibility.Visible)
        {
            CloseRemoteEmailBinding();
            SetRemoteStatus("");
            return;
        }
        await RunRemoteActionAsync("正在读取邮箱状态…", async () =>
        {
            var state = await RemoteLink.GetAccountEmailAsync();
            if (!RemoteLink.State.SignedIn) return;
            if (!state.Ok)
                SetRemoteStatus(state.Error ?? "无法读取邮箱状态。", error: true);
            else if (!state.Available)
                SetRemoteStatus("服务端尚未配置验证码邮件。", error: true);
            else
            {
                _remoteEmailBound = !string.IsNullOrEmpty(state.Email);
                RemoteCredentialEmail.Text = _remoteEmailBound ? "已绑定邮箱 " + state.Email : "";
                RemoteCredentialAction.SelectedIndex = 0;
                RemoteEmailBindingPanel.Visibility = Visibility.Visible;
                SetRemoteStatus("");
            }
        });
        if (RemoteEmailBindingPanel.Visibility == Visibility.Visible)
        {
            if (_remoteEmailBound) RemoteCredentialAction.Focus();
            else RemoteBindingAddress.Focus();
        }
    }

    private void RemoteCredentialAction_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RemoteBindingSubmitButton == null) return;
        ClearRemoteCredentialInputs();
        UpdateRemoteEmailBinding(RemoteLink.State.SignedIn);
        if (RemoteEmailBindingPanel.Visibility == Visibility.Visible && !_remoteBusy)
            SetRemoteStatus("");
    }

    private void RemoteBindingInput_Changed(object sender, RoutedEventArgs e)
    {
        bool emailEdited = ReferenceEquals(sender, RemoteBindingAddress);
        ClearRemoteFormStatus(RemoteEmailBindingPanel, includeSuccess: emailEdited);
        if (emailEdited)
        {
            _remoteEmailBinding = null;
            RemoteBindingCode?.Clear();
        }
        if (RemoteBindingSubmitButton != null) UpdateRemoteEmailBinding(RemoteLink.State.SignedIn);
    }

    private async void RemoteBindingSendCode_Click(object sender, RoutedEventArgs e)
    {
        if (!RemoteBindingSendCodeButton.IsEnabled) return;
        bool sent = false;
        await RunRemoteActionAsync("正在验证当前密码并发送验证码…", async () =>
        {
            string password = RemoteBindingPassword.Password;
            RemoteBindingPassword.Clear();
            var challenge = _remoteEmailBound
                ? await RemoteLink.SendCredentialChangeCodeAsync(RemoteCredentialChange, password)
                : await RemoteLink.SendEmailBindingCodeAsync(RemoteBindingAddress.Text.Trim(), password);
            if (!RemoteLink.State.SignedIn) return;
            RemoteBindingCode.Clear();
            _remoteEmailBinding = challenge;
            sent = true;
            SetRemoteStatus("验证码已发送，10 分钟内有效。", successful: true, form: RemoteEmailBindingPanel);
        }, RemoteEmailBindingPanel);
        if (sent) RemoteBindingCode.Focus();
    }

    private async void RemoteBindingSubmit_Click(object sender, RoutedEventArgs e)
    {
        if (!RemoteBindingSubmitButton.IsEnabled || _remoteEmailBinding is not { } challenge) return;
        if (!_remoteEmailBound)
        {
            await RunRemoteActionAsync("正在绑定邮箱…", async () =>
            {
                var result = await RemoteLink.BindAccountEmailAsync(challenge, RemoteBindingCode.Text.Trim());
                if (!result.Ok)
                {
                    SetRemoteStatus(result.Error ?? "绑定失败。", error: true, form: RemoteEmailBindingPanel);
                    return;
                }
                CloseRemoteEmailBinding();
                SetRemoteStatus("已绑定邮箱 " + result.Email, successful: true);
            }, RemoteEmailBindingPanel);
            return;
        }

        var change = RemoteCredentialChange;
        bool passwordChange = change == RemoteLink.CredentialChange.Password;
        string value = passwordChange ? RemoteCredentialPassword.Password : RemoteCredentialUsername.Text.Trim();
        string currentName = RemoteLink.State.Username;
        await RunRemoteActionAsync(passwordChange ? "正在修改密码…" : "正在修改用户名…", async () =>
        {
            var result = await RemoteLink.ChangeCredentialAsync(change, challenge, RemoteBindingCode.Text.Trim(), value);
            if (!result.Ok)
            {
                SetRemoteStatus(result.Error ?? "修改失败。", error: true, form: RemoteEmailBindingPanel);
                return;
            }
            CloseRemoteEmailBinding();
            if (passwordChange && !RemoteLink.State.SignedIn)
            {
                RemoteUserBox.Text = currentName;
                RemotePasswordBox.Clear();
            }
            SetRemoteStatus(passwordChange ? "密码已修改，请用新密码重新登录。" : "用户名已修改。", successful: true);
        }, RemoteEmailBindingPanel);
        if (passwordChange && !RemoteLink.State.SignedIn) RemotePasswordBox.Focus();
    }
}
