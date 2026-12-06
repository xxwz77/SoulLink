using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Core;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal sealed partial class RdpRenderClient
{
    private sealed record RecoveryTarget(RdpRenderConnection Connection, ModuleMessaging.RdpTarget Target, string? PasswordCipher);

    private RecoveryTarget? _recoveryTarget;
    private bool _displayRecoveryAttempted;
    private CancellationTokenSource? _displayRecoveryCancellation;

    private async Task RecoverAfterDisplayFailureAsync(Process process, RecoveryTarget target, RdpSessionOperation.Session login)
    {
        _displayRecoveryAttempted = true;
        using var cancellation = new CancellationTokenSource();
        _displayRecoveryCancellation = cancellation;
        CompleteExit(process, recovering: true);
        bool recovered = false;
        try
        {
            if (_remoteMask != null && !await _remoteMask.StopAsync())
                ApplicationLog.Write("RDP", "远程显示驱动故障后尚未确认旧遮罩隐藏", _sessionName);
            await CleanupDirectoryAsync();
            recovered = await ReconnectOriginalDisplayAsync(target, login, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            ApplicationLog.Write("RDP", $"原会话画面恢复失败 · {error.GetType().Name}", _sessionName);
        }
        finally
        {
            _displayRecoveryCancellation = null;
        }

        if (recovered && !_closing) Tick();
        else if (!_closing) await CloseAsync();
    }

    private async Task<bool> ReconnectOriginalDisplayAsync(RecoveryTarget target, RdpSessionOperation.Session login,
        CancellationToken cancellationToken)
    {
        bool CanReconnect() => !cancellationToken.IsCancellationRequested && RecoveryStillAuthorized(target);
        RdpSessionOperation.Session? ReadOriginalLogin()
            => RdpSessionOperation.FindConnectionTarget(target.Target.User, target.Target.Login, 0, login.Id, login).session;
        bool OriginalLoginIsDisconnected() => CanReconnect() && ReadOriginalLogin() is { State: "Disc" };

        ApplicationLog.Write("RDP", $"Windows 远程显示驱动故障 · 等待原会话 {login.Id} 断开后恢复画面", _sessionName);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            if (!CanReconnect()) return false;
            if (!OriginalLoginIsDisconnected()) continue;

            var password = await Task.Run(() => SecretBox.Unprotect(target.PasswordCipher), cancellationToken);
            if (string.IsNullOrEmpty(password) || password.Contains('\r') || password.Contains('\n') || !CanReconnect())
                return false;

            _startupRenderMode ??= _mode;
            _mode = RdpRenderMode.Normal;
            _firstGraphicsAt = null;
            _firstFrameLogged = false;
            _rendererLogged = false;
            _waitingForFrameLogged = false;
            _reconnecting = false;
            _viewportShownAt = null;
            _remoteMask = FreeRdpMaskLease.Create(target.Connection.Account, target.Connection.Host);
            ApplicationLog.Write("RDP", $"已核对 Windows 会话 {login.Id} · 尝试恢复原会话画面", _sessionName);
            if (!await StartRenderClientAsync(target.Connection with { Password = password }, cancellationToken,
                    OriginalLoginIsDisconnected))
                break;

            for (int verify = 0; verify < 6 && CanReconnect(); verify++)
            {
                if (ReadOriginalLogin() is { State: "Active" })
                {
                    ApplicationLog.Write("RDP", $"Windows 会话 {login.Id} 的原登录保持一致 · 已收到新画面", _sessionName);
                    return true;
                }
                await Task.Delay(250, cancellationToken);
            }
            break;
        }
        ApplicationLog.Write("RDP", $"原会话 {login.Id} 画面恢复未确认 · 已结束重试", _sessionName);
        return false;
    }

    private bool RecoveryStillAuthorized(RecoveryTarget recovery)
    {
        var config = App.Config;
        var current = config.Accounts.Find(candidate => candidate.Id == recovery.Target.Id);
        return !_closing && IsWindow(_parent) && current is { RdpBackend: RdpClientBackend.FreeRdp }
            && ReferenceEquals(current, recovery.Connection.Account)
            && current.PasswordCipher == recovery.PasswordCipher
            && (current.RdpH264HardwareDecode && current.RdpGraphicsCodecMode != RdpGraphicsCodecMode.NonAvc)
                == recovery.Connection.HardwareDecode
            && NormalizeCodecMode(current.RdpGraphicsCodecMode) == recovery.Connection.GraphicsCodecMode
            && FreeRdpMaskRole.IsConfigured(recovery.Target, current, AccountScope.IsAllowed(current, config),
                config.Settings.IsRemoteControlEnabledFor(recovery.Target.Id), ExperimentalModule.Enabled);
    }
}
