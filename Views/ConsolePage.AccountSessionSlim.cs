using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private bool _syncingSessionSlimControl;
    private bool _gameSlimBusy;
    private Account? _gameSlimAccount;
    private string? _gameSlimResult;

    private void WireAccountSessionSlimControl()
    {
        Loaded += (_, _) => AccountSessionSlimming.Changed += OnAccountSessionSlimStatusChanged;
        Unloaded += (_, _) => AccountSessionSlimming.Changed -= OnAccountSessionSlimStatusChanged;
    }

    private void OnAccountSessionSlimStatusChanged(Account account)
    {
        if (ReferenceEquals(_editing?.Account, account)) RefreshAccountSessionSlimControl(account);
    }

    private void RefreshAccountSessionSlimControl(Account account, string? message = null)
    {
        RefreshGameSlim(account);
        _syncingSessionSlimControl = true;
        try { AccountSessionSlimCheck.IsChecked = account.SessionSlimEnabled; }
        finally { _syncingSessionSlimControl = false; }

        AccountSessionSlimCheck.IsEnabled = !AccountSessionSlimming.IsSaving(account) &&
            (account.SessionSlimEnabled || AccountSessionSlimming.CanEnable(account, out _));
        string detail = message ?? AccountSessionSlimming.Describe(account);
        if (AccountSessionSlimHint.Text == detail) return;
        AccountSessionSlimHint.Text = detail;
        UIElementAutomationPeer.FromElement(AccountSessionSlimHint)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void RefreshGameSlim(Account account)
    {
        bool allowed = AccountSessionSlimming.CanEnable(account, out var reason);
        GameSlimButton.IsEnabled = allowed && !_gameSlimBusy && !AccountSessionSlimming.IsSaving(account);
        const string description = "仅精简当前登录，先预览再执行。保留桌面、游戏、BGI 和远控。";
        GameSlimButton.ToolTip = allowed ? description : reason;
        GameSlimHint.Text = !allowed ? reason : ReferenceEquals(_gameSlimAccount, account) && _gameSlimResult != null
            ? _gameSlimResult : description;
    }

    private async void GameSlim_Click(object sender, RoutedEventArgs e)
    {
        if (_gameSlimBusy || App.IsMainUiQaFixture || _editing?.Account is not { } account) return;
        var target = ModuleMessaging.RdpTarget.From(account);
        var config = App.Config;
        var savedOwner = account.SessionSlimOwnerSid;
        bool Current() => GameSlimButton.IsVisible && ReferenceEquals(_editing?.Account, account) &&
            ReferenceEquals(config, App.Config) && target == ModuleMessaging.RdpTarget.From(account) &&
            savedOwner == account.SessionSlimOwnerSid && !AccountSessionSlimming.IsSaving(account) &&
            AccountSessionSlimming.CanEnable(account, out _) &&
            UserBox.Text.Trim() == target.Login && RdpSessionOperation.NormalizeHost(HostBox.Text) == target.Host &&
            int.TryParse(PortBox.Text, out int port) && port == (target.Port > 0 ? target.Port : 3389);
        bool Granted() => !Dispatcher.HasShutdownStarted && Dispatcher.Invoke(Current);
        _gameSlimBusy = true;
        _gameSlimAccount = account;
        _gameSlimResult = "正在核验此账号的 RDP 登录…";
        RefreshGameSlim(account);
        try
        {
            if (!Current())
            {
                _gameSlimResult = "请先保存当前账号的连接参数，再执行精简。";
                return;
            }
            var (login, error) = await Task.Run(() => RdpSessionOperation.FindLocal(target.User, target.Login, target.SessionId));
            if (login is not { State: "Active" } || (target.SessionId > 0 && login.Id != target.SessionId) ||
                (!string.IsNullOrEmpty(savedOwner) && login.OwnerSid != savedOwner) || !Current())
            {
                _gameSlimResult = error ?? "未核验到当前账号的活动 RDP 会话，未执行精简。";
                return;
            }
            var preview = await Task.Run(() => SessionSlimmer.PreviewGame(login, target.User));
            if (!Current()) { _gameSlimResult = "目标已变化，已取消。"; return; }
            if (!preview.Valid || !preview.Any) { _gameSlimResult = preview.Message; return; }
            if (!ThemedMessage.Confirm(Window.GetWindow(this), $"游戏精简 · {target.User} · 会话 {login.Id}",
                preview.Message + "\n\n请先保存未提交的反馈并结束游戏栏录制。确定继续？", danger: true) ||
                !Current()) { _gameSlimResult = "已取消，未修改会话。"; return; }
            _gameSlimResult = "正在精简…";
            RefreshGameSlim(account);
            var result = await Task.Run(() => SessionSlimmer.ApplyGame(login, target.User, preview, Granted));
            _gameSlimResult = $"会话 {login.Id} · {result.Message}";
            ApplicationLog.Write("session-slim", "游戏精简 · " + _gameSlimResult, target.User);
        }
        catch (Exception ex)
        {
            _gameSlimResult = "精简未完成，请核对当前登录和权限。";
            ApplicationLog.Write("session-slim", $"游戏精简未完成 · {ex.GetType().Name}", target.User);
        }
        finally
        {
            _gameSlimBusy = false;
            if (_editing?.Account is { } editing) RefreshGameSlim(editing);
        }
    }

    private async void AccountSessionSlim_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingConfig || _syncingSessionSlimControl || _editing?.Account is not { } account) return;
        bool requested = AccountSessionSlimCheck.IsChecked == true;
        if (requested == account.SessionSlimEnabled) return;
        var message = await AccountSessionSlimming.SetEnabledAsync(account, requested);
        if (ReferenceEquals(_editing?.Account, account)) RefreshAccountSessionSlimControl(account, message);
    }
}
