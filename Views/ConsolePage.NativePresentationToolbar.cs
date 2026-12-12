using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private sealed record NativePresentationMenu(NativeTabLiveView View, Button Anchor, long Generation, int Attempt);
    private NativePresentationMenu? _nativePresentationMenuOwner;

    private NativeTabLiveView? CurrentNativePresentationView() =>
        _viewing!=null && _nativeTabs.TryGetValue(_viewing.Account.Id,out var tab) &&
        ReferenceEquals(tab.Row,_viewing) && OwnsNativeTab(tab) ? tab.Live : null;

    private bool UseTileConnectionCommands(UserRow row)
    {
        if (_isFullScreen || CurrentLayoutMode == ConsoleLayoutMode.Single || !_openedIds.Contains(row.Account.Id))
            return false;
        if (HasNativeTab(row))
            return _nativeTabs.TryGetValue(row.Account.Id, out var tab) && OwnsNativeTab(tab) &&
                tab.Live?.ShowsConnectionInfo == true;
        return FindTile(row) is { Console.IsConnected: true };
    }

    private NativeTabLiveView? NativePresentationOwner(Button anchor)
    {
        if (ReferenceEquals(anchor, BtnNativeViewMode) || ReferenceEquals(anchor, BtnFullScreenNativeViewMode))
        {
            if (_viewing is not { } row || (ReferenceEquals(anchor, BtnFullScreenNativeViewMode) ? !_isFullScreen :
                _isFullScreen || UseTileConnectionCommands(row))) return null;
            return CurrentNativePresentationView();
        }
        return anchor.Tag is NativeTab tab && OwnsNativeTab(tab) && UseTileConnectionCommands(tab.Row) &&
            tab.Live is { } live && ReferenceEquals(anchor, live.TilePresentationModeButton) ? live : null;
    }

    private void RefreshNativePresentationToolbar()
    {
        var owner=CurrentNativePresentationView();
        var presentation=owner?.ReadPresentation();
        if(owner!=null)BtnFullScreen.IsEnabled=presentation!=null;
        BtnNativeViewMode.Visibility = presentation != null && !_isFullScreen && _viewing is { } row &&
            !UseTileConnectionCommands(row) ? Visibility.Visible : Visibility.Collapsed;
        BtnFullScreenNativeViewMode.Visibility = presentation != null ? Visibility.Visible : Visibility.Collapsed;
        if (presentation is { } state)
        {
            var (label, detail, automationName) = DescribeNativePresentation(state);
            NativeViewModeLabel.Text = label.Replace("画面：", "");
            BtnFullScreenNativeViewMode.Content = NativeViewModeLabel.Text;
            BtnNativeViewMode.ToolTip = BtnFullScreenNativeViewMode.ToolTip = detail;
            AutomationProperties.SetName(BtnNativeViewMode, automationName);
            AutomationProperties.SetName(BtnFullScreenNativeViewMode, automationName);
        }
        foreach (var tab in _nativeTabs.Values)
        {
            if (tab.Live is not { } live) continue;
            var button = live.TilePresentationModeButton;
            var tile = UseTileConnectionCommands(tab.Row) ? live.ReadPresentation() : null;
            button.Visibility = tile.HasValue ? Visibility.Visible : Visibility.Collapsed;
            if (tile is not { } tileState) continue;
            var (label, detail, automationName) = DescribeNativePresentation(tileState);
            if (button.Content is TextBlock modeLabel)
            {
                string compact = tileState.Requested == DevGraphicsMode.Auto
                    ? label.Replace("画面：", "").Replace("等待远端遮罩", "等遮罩")
                    : label.Split(" · ")[0].Replace("画面：", "");
                modeLabel.Text = compact + " ▾";
            }
            button.ToolTip = $"{label}\n{detail}";
            AutomationProperties.SetName(button, $"{tab.Account.Caption} · {automationName}");
        }
        if (_nativePresentationMenuOwner is { } menu && ReadNativeMenuPresentation(menu) is { } menuState)
            RefreshNativePresentationMenu(menuState);
        else
        {
            _nativePresentationMenuOwner = null;
            if (NativeViewModeMenu.IsOpen) NativeViewModeMenu.IsOpen = false;
        }
    }

    private static (string Label, string Detail, string AutomationName) DescribeNativePresentation(NativeTabPresentationStatus state)
    {
        string label=state.Freeze switch
        {
            NativeTabFreezeState.AwaitingMaskFrame=>"正在等待远端遮罩画面",
            NativeTabFreezeState.Retained=>"画面：本地已冻结 · 连接保持",
            NativeTabFreezeState.Settling=>"正在暂停 · 连接保持",
            NativeTabFreezeState.WaitingForFirst=>"等待首帧 · 连接保持",
            NativeTabFreezeState.TimedOut=>"暂停未完成 · 连接保持",
            NativeTabFreezeState.Resuming=>"正在恢复刷新 · 连接保持",
            _ when state.Requested == DevGraphicsMode.Reduced && state.Effective == DevActualGraphicsMode.Normal => "正在切换降帧",
            _ when state.Requested == DevGraphicsMode.Normal && state.Effective == DevActualGraphicsMode.Reduced => "正在恢复正常渲染",
            _=>state.Requested==DevGraphicsMode.Reduced?"画面：降帧":"画面：正常"
        };
        string detail=state.Freeze switch
        {
            NativeTabFreezeState.AwaitingMaskFrame=>"正在接收此会话的远端遮罩画面。",
            NativeTabFreezeState.Retained=>"保留此会话最后一张已显示的画面，不再更新或传入键鼠；远端继续传输。",
            NativeTabFreezeState.Settling=>"正在结束已经开始的本地绘制；不再开始新的本地拷贝，远端继续传输。",
            NativeTabFreezeState.WaitingForFirst=>"还没有可保留的画面；恢复渲染后显示首帧。远端继续传输。",
            NativeTabFreezeState.TimedOut=>"已恢复上一个显示模式；可再选择暂停。远端继续传输。",
            NativeTabFreezeState.Resuming=>"等待同一连接重新提交画面。",
            _=>"只改变本地显示，保持当前会话；不会暂停远端传输。"
        };
        bool requestsRemote=state.Requested==DevGraphicsMode.RemotePause || state.AutoRemotePauseRequested;
        bool resuming=state.RemoteOutput==DevNativeOutputState.ResumeWritten ||
            state.RemoteOutput==DevNativeOutputState.SuppressWritten && !requestsRemote;
        if(resuming)
        {
            label="正在恢复远端输出 · 连接保持";
            detail="等待同一连接的新画面。";
        }
        else if(state.Requested==DevGraphicsMode.RemotePause)
        {
            bool sent=state.RemoteOutput==DevNativeOutputState.SuppressWritten;
            label=state.Effective==DevActualGraphicsMode.RemotePaused?"画面：RDP 已暂停":
                sent?"画面：已发送停传请求":
                state.RemotePauseFailed?"画面：本地已冻结 · 停传请求失败":
                state.Freeze==NativeTabFreezeState.Retained?"画面：本地已冻结 · 等待停传核验":label;
            detail=sent?"已向远端发送停传请求，连接保持。":
                state.RemotePauseFailed?"停传请求未能写出，继续本地停绘。":
                "保留最后一帧。仅在核实此账号会话中的 BetterGI 空闲后才请求远端停传。";
        }
        else if(state.Requested==DevGraphicsMode.Auto)
        {
            bool sent=state.RemoteOutput==DevNativeOutputState.SuppressWritten;
            label=state.Frozen?(state.Effective==DevActualGraphicsMode.RemotePaused
                ?"画面：自动 · RDP 已暂停":"画面：自动 · 已发送停传请求"):state.Freeze switch
            {
                NativeTabFreezeState.AwaitingMaskFrame=>"画面：自动 · 等待远端遮罩",
                NativeTabFreezeState.Retained when state.RemotePauseFailed=>"画面：自动 · 本地已冻结 · 停传请求失败",
                NativeTabFreezeState.Retained when state.WaitingForRemoteFreeze=>"画面：自动 · 本地已冻结 · 等待停传核验",
                NativeTabFreezeState.Retained=>"画面：自动 · 本地已冻结",
                NativeTabFreezeState.Settling=>"画面：自动 · 正在暂停",
                NativeTabFreezeState.WaitingForFirst=>"画面：自动 · 等待唤醒",
                NativeTabFreezeState.TimedOut=>"画面：自动 · 已恢复刷新",
                NativeTabFreezeState.Resuming=>"画面：自动 · 正在恢复刷新",
                _=>"画面：自动 · 刷新中"
            };
            string activity=state.AutoBgi.Activity switch
            {
                BgiRuntimeStatus.Activity.Active=>"运行中",
                BgiRuntimeStatus.Activity.Starting=>"启动中",
                BgiRuntimeStatus.Activity.Idle=>state.AutoBgi.IdleElapsed?"空闲已达阈值":"空闲计时中",
                _=>"状态未知"
            };
            string transport=sent?"已向远端发送停传请求。":state.RemoteOutput==DevNativeOutputState.ResumeWritten
                ?"已请求恢复远端传输，等待新画面。":state.RemotePauseFailed
                ?"停传请求未能写出，继续本地停绘。":state.AutoRemotePauseRequested
                    ?"正在核验同一会话的 BetterGI 空闲状态。":state.AutoPauseTargetUnavailable
                        ?"未取得可核验的 BetterGI 实例，当前继续接收远端画面。":!state.RemotePauseSupported
                        ?"当前连接只支持本地停绘。":"远端继续传输。";
            detail=$"BetterGI {activity}。无操作时保留最后一帧，点击画面或使用键盘可恢复刷新。{transport}";
        }
        if(state.SupportsLocalModes && !state.SupportsReduced)detail+=" 当前 GPU 运行时未提供本地降帧。";
        string automationName=label+(state.RemotePauseSupported?"，切换画面模式":"，切换本地画面模式");
        return (label, detail, automationName);
    }

    private void RefreshNativePresentationMenu(NativeTabPresentationStatus state)
    {
        UpdateOption(NativeViewModeNormal, DevGraphicsMode.Normal);
        UpdateOption(NativeViewModeReduced, DevGraphicsMode.Reduced, "当前画面运行时不支持前台降帧。");
        UpdateOption(NativeViewModeHidden, DevGraphicsMode.Hidden, "当前画面运行时不支持本地暂停。");
        UpdateOption(NativeViewModeAuto, DevGraphicsMode.Auto, "当前画面运行时不支持自动模式。");
        UpdateOption(NativeViewModeRemotePause, DevGraphicsMode.RemotePause, "当前连接未提供远端停传能力。");

        void UpdateOption(MenuItem item, DevGraphicsMode mode, string? unavailable = null)
        {
            item.IsChecked = state.Requested == mode;
            item.IsEnabled = state.SupportsMode(mode);
            item.ToolTip = item.IsEnabled ? null : unavailable;
            ToolTipService.SetShowOnDisabled(item, unavailable != null);
        }
    }

    private void BtnNativeViewMode_Click(object sender,RoutedEventArgs e)
    {
        if (sender is not Button anchor || !PrepareNativePresentationMenu(anchor)) return;
        if(!App.IsMainUiQaFixture)NativeViewModeMenu.IsOpen=true;
    }

    private void BtnNativeViewMode_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button anchor || !PrepareNativePresentationMenu(anchor)) e.Handled = true;
    }

    private bool PrepareNativePresentationMenu(Button anchor)
    {
        var owner = NativePresentationOwner(anchor);
        if (owner == null) return false;
        var (picture, ready) = owner.ReadPictureStatus();
        if (!ready || owner.ReadPresentation() is not { } state) return false;
        _nativePresentationMenuOwner = new(owner, anchor, picture.Generation, picture.Attempt);
        RefreshNativePresentationMenu(state);
        NativeViewModeMenu.PlacementTarget=anchor;
        NativeViewModeMenu.Placement=PlacementMode.Bottom;
        return true;
    }

    private NativeTabPresentationStatus? ReadNativeMenuPresentation(NativePresentationMenu menu)
    {
        if (!ReferenceEquals(menu.View, NativePresentationOwner(menu.Anchor))) return null;
        var (picture, ready) = menu.View.ReadPictureStatus();
        return ready && picture.Generation == menu.Generation && picture.Attempt == menu.Attempt
            ? menu.View.ReadPresentation() : null;
    }

    private void NativeViewModeItem_Click(object sender,RoutedEventArgs e)
    {
        if (_nativePresentationMenuOwner is not { } menu || ReadNativeMenuPresentation(menu) is not { } state) return;
        DevGraphicsMode? requested=ReferenceEquals(sender,NativeViewModeNormal)?DevGraphicsMode.Normal:
            ReferenceEquals(sender,NativeViewModeAuto)?DevGraphicsMode.Auto:
            ReferenceEquals(sender,NativeViewModeReduced)?DevGraphicsMode.Reduced:
            ReferenceEquals(sender,NativeViewModeHidden)?DevGraphicsMode.Hidden:
            ReferenceEquals(sender,NativeViewModeRemotePause)?DevGraphicsMode.RemotePause:null;
        if (requested is {} valid && state.SupportsMode(valid) &&
            menu.View.SetPresentation(valid) is { } applied && applied.Requested == valid)
        {
            var account = menu.Anchor.Tag is NativeTab tile ? tile.Account : _viewing?.Account;
            if (account != null) SaveNativeStartupMode(account, valid);
        }
        RefreshNativePresentationToolbar();
    }

    private void SaveNativeStartupMode(Account account, DevGraphicsMode mode)
    {
        RdpRenderMode? configured = mode switch
        {
            DevGraphicsMode.Normal => RdpRenderMode.Normal,
            DevGraphicsMode.Auto => RdpRenderMode.Auto,
            DevGraphicsMode.Reduced => RdpRenderMode.Reduced,
            DevGraphicsMode.Hidden => RdpRenderMode.Off,
            _ => null
        };
        if (configured is not { } saved || account.RdpInitialRenderMode == saved) return;
        account.RdpInitialRenderMode = saved;
        ConfigStore.Save(App.Config);
        if (ReferenceEquals(_editing?.Account, account)) LoadFreeRdpSettings(account);
    }
}
