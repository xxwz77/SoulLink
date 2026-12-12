using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SoulLink.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private IExperimentalRdpRender? _freeRdpAdapterProbeFeature;
    private Task<RdpHardwareDecodeAdapters?>? _freeRdpAdapterProbe;

    internal Task PrepareRdpForBgiAsync(Relay.SessionExplorer.Binding binding, CancellationToken ct)
    {
        foreach(var tab in _nativeTabs.Values)
        {
            if(!OwnsNativeTab(tab) || tab.Live is not {} live ||
                live.ReadPresentation() is not {Requested:DevGraphicsMode.RemotePause} ||
                live.ReadNativeLogoffOwner() is not {} owner || owner.Windows.Id!=binding.SessionId ||
                owner.Windows.OwnerSid!=binding.OwnerSid || owner.Windows.LogonTime!=binding.LogonTime) continue;
            // Retain the last local frame, but revoke the wire request before launching BetterGI.
            live.SetPresentation(DevGraphicsMode.Hidden);
        }
        var matches = _rows.Where(row => row.Console is { UsesFreeRdp: true, IsConnected: true } console &&
            console.CurrentSessionId == binding.SessionId && console.MatchesConnectedTarget(row.Account)).Take(2).ToArray();
        if (matches.Length != 1 || Relay.SessionExplorer.Inspect(binding.SessionId) != binding ||
            RdpSessionOperation.ResolveOwner(matches[0].Account.EffectiveRdpUserName) != binding.OwnerSid)
            return Task.CompletedTask;

        return matches[0].Console!.PrepareFreeRdpForBgiAsync(ct);
    }

    private void RefreshFreeRdpModuleUi()
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(RefreshFreeRdpModuleUi);
            return;
        }

        RefreshSoulLinkRdpModule();
        if (!ReferenceEquals(_freeRdpAdapterProbeFeature, ExperimentalModule.RenderFeature)) StartFreeRdpAdapterProbe(null);
        LoadFreeRdpSettings(_editing?.Account);
        RefreshFreeRdpViewOps();
    }

    private void LoadFreeRdpSettings(Account? account)
    {
        var wasLoading = _loadingConfig;
        _loadingConfig = true;
        try
        {
            RefreshSoulLinkNativeEntry(account);
            RefreshAccountAutoConnectCheck();
            RefreshNativeAccountVideoSettings(account);
            bool devChoice = ShowManualRdpChoice(account) || account?.RdpBackend==RdpClientBackend.SoulLink;
            var manualTarget=ManualDevTarget(account);
            _manualDevRdp?.Bind(manualTarget,devChoice);
            _manualDevRdp?.SelectManual(account?.RdpBackend==RdpClientBackend.SoulLink);
            RefreshNativeRdpBackendOption(devChoice, manualTarget);
            bool eligible = RdpConsole.FreeRdpEligibleFor(account);
            var renderFeature = eligible ? ExperimentalModule.RenderFeature : null;
            bool available = renderFeature != null;
            RdpClientConfigPanel.Visibility = eligible || devChoice ? Visibility.Visible : Visibility.Collapsed;
            RdpClientDetailsPanel.Visibility = RdpClientConfigPanel.Visibility;
            RdpAutoModeSettings.Visibility = CanEditRdpAutoMode(account) ? Visibility.Visible : Visibility.Collapsed;
            FreeRdpBackendOption.IsEnabled = available;
            FreeRdpModuleHint.Visibility = eligible && !available ? Visibility.Visible : Visibility.Collapsed;
            FreeRdpPresenterOptions.Visibility = renderFeature?.HasNativePresenter == true ? Visibility.Visible : Visibility.Collapsed;
            FreeRdpCodecOptions.Visibility = renderFeature?.HasCodecPreferences == true ? Visibility.Visible : Visibility.Collapsed;
            if (eligible && !available) FreeRdpModuleHint.Text = ExperimentalModule.FreeRdpUnavailableReason;
            AccountPauseMasks.Visibility = renderFeature?.HasPauseMaskSettings == true
                ? Visibility.Visible : Visibility.Collapsed;
            if (account != null && AccountPauseMasks.Visibility == Visibility.Visible)
            {
                AccountTransportMask.Load(account);
                AccountFrontendMask.Load(account);
            }
            if (account == null)
            {
                if (ExperimentalModule.RenderFeature == null) StartFreeRdpAdapterProbe(null);
                return;
            }

            bool manualSelected=account.RdpBackend==RdpClientBackend.SoulLink;
            if(manualSelected)RdpBackendCombo.SelectedItem=SoulLinkRdpBackendOption;
            else SelectByTag(RdpBackendCombo, ((int)account.RdpBackend).ToString());
            ShowManualBlockIfNeeded(_editing,manualTarget);
            SelectByTag(FreeRdpRenderModeCombo, ((int)account.RdpInitialRenderMode).ToString());
            FreeRdpPresenterCombo.SelectedIndex = account.RdpUseNativeDxgi ? 1 : 0;
            FreeRdpCodecCombo.SelectedValue = account.EffectiveRdpGraphicsCodecMode;
            var decodePreference = account.EffectiveRdpH264DecodePreference;
            FreeRdpDecodeSoftware.IsChecked = decodePreference == RdpH264DecodePreference.Software;
            FreeRdpDecodeIntegrated.IsChecked = decodePreference == RdpH264DecodePreference.HardwareIntegrated;
            FreeRdpDecodeDiscrete.IsChecked = decodePreference == RdpH264DecodePreference.HardwareDiscrete;
            if (account.RdpBackend == RdpClientBackend.FreeRdp) StartFreeRdpAdapterProbe(renderFeature);
            UpdateFreeRdpDecodeOptions(account, renderFeature);
            FreeRdpReducedFpsBox.Text = account.RdpReducedFrameRate.ToString(CultureInfo.InvariantCulture);
            FreeRdpBgiIdleBox.Text = account.RdpBgiIdleSeconds.ToString(CultureInfo.InvariantCulture);
            FreeRdpInputIdleBox.Text = account.RdpInputIdleSeconds.ToString(CultureInfo.InvariantCulture);
            UpdateBackendSettingLabels(account.RdpBackend,manualSelected);
        }
        finally { _loadingConfig = wasLoading; }
    }

    private void UpdateBackendSettingLabels(RdpClientBackend backend,bool manual=false)
    {
        bool freeRdp = !manual && backend == RdpClientBackend.FreeRdp;
        FreeRdpConfigPanel.Visibility = freeRdp && FreeRdpBackendOption.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        RdpAutoModeSettings.Visibility = CanEditRdpAutoMode(_editing?.Account) ? Visibility.Visible : Visibility.Collapsed;
        bool capturedKeyboard = backend == RdpClientBackend.SoulLink;
        NativeKeyboardRouting.Visibility = capturedKeyboard ? Visibility.Visible : Visibility.Collapsed;
        KeyboardCombo.Visibility = capturedKeyboard ? Visibility.Collapsed : Visibility.Visible;
        PortsCheck.ToolTip = freeRdp ? "此 FreeRDP Windows 客户端不支持 COM 端口重定向，需使用 Windows RDP。" : null;
    }

    private void RefreshNativeRdpBackendOption(bool show, SoulLinkNativeTarget? target)
    {
        SoulLinkRdpBackendOption.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SoulLinkRdpBackendOption.IsEnabled = _isMainQaView || (_normalDevRdpEnrollment != null &&
            (_supportsConfiguredRdpTargets || target != null && ExactNativeTabTarget(target) != null));
        SoulLinkRdpBackendOption.ToolTip = !show || SoulLinkRdpBackendOption.IsEnabled ? null :
            _normalDevRdpEnrollment == null ? NativeRdpUnavailableReason() :
            "请更新 SoulLink RDP 模块以连接自己的 Windows 账号。";
    }

    private void RdpBackend_DropDownOpened(object? sender, EventArgs e)
    {
        var account = _editing?.Account;
        var target = ManualDevTarget(account);
        bool show = ShowManualRdpChoice(account) || account?.RdpBackend == RdpClientBackend.SoulLink;
        bool refreshPanel = _normalDevRdpEnrollment == null && account?.RdpBackend == RdpClientBackend.SoulLink;
        if (_normalDevRdpEnrollment == null) RefreshSoulLinkRdpModule();
        RefreshNativeRdpBackendOption(show, target);
        if (refreshPanel)
        {
            _manualDevRdp.Bind(target, show);
            ShowManualBlockIfNeeded(_editing, target);
        }
    }

    private void RdpBackend_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if(_loadingConfig || _editing is not { } row || RdpBackendCombo.SelectedItem==null)return;
        var backend=(RdpClientBackend)TagOf(RdpBackendCombo,(int)row.Account.RdpBackend);
        if(backend==RdpClientBackend.SoulLink && !SoulLinkRdpBackendOption.IsEnabled ||
           backend==RdpClientBackend.FreeRdp && !FreeRdpBackendOption.IsEnabled)return;
        if(backend is not (RdpClientBackend.Windows or RdpClientBackend.FreeRdp or RdpClientBackend.SoulLink))return;
        bool changed=row.Account.RdpBackend!=backend;
        bool leavingNative=changed && row.Account.RdpBackend==RdpClientBackend.SoulLink;
        row.Account.RdpBackend=backend;
        if(changed && backend==RdpClientBackend.SoulLink && row.Account.RdpNativeGraphicsAdapter==null &&
            _nativeRdpModule is Plugins.ISoulLinkRdpDevicePolicy policy && IsNativeGpuAccount(row.Account))
            row.Account.RdpNativeGraphicsAdapter=policy.DefaultDevice;
        if(leavingNative)_=StopNativeBackgroundAsync(row.Account.Id);
        RefreshExistingScaleChoiceFor(row.Account);
        var wasLoadingScale=_loadingConfig;
        _loadingConfig=true;
        try{SelectByTag(ScaleCombo,ReadScaleChoice(row.Account).ToString(CultureInfo.InvariantCulture));}
        finally{_loadingConfig=wasLoadingScale;}
        if(changed && backend!=RdpClientBackend.SoulLink && CloseNativeTab(row))RenderTabs();
        _manualDevRdp.Bind(ManualDevTarget(row.Account),ShowManualRdpChoice(row.Account) || backend==RdpClientBackend.SoulLink);
        _manualDevRdp.SelectManual(backend==RdpClientBackend.SoulLink);
        ShowManualBlockIfNeeded(row,ManualDevTarget(row.Account));
        UpdateBackendSettingLabels(backend,backend==RdpClientBackend.SoulLink);
        RefreshAccountAutoConnectCheck();
        RefreshNativeAccountVideoSettings(row.Account);
        if(!changed)return;
        _nativeAutoNotice.Remove(row.Account.Id);
        if(backend==RdpClientBackend.FreeRdp && !_isMainQaView)StartFreeRdpAdapterProbe(ExperimentalModule.RenderFeature);
        if(!_isMainQaView)
        {
            UpdateFreeRdpDecodeOptions(row.Account,ExperimentalModule.RenderFeature);
            ConfigStore.Save(App.Config);
        }
        CfgSub.Text=backend==RdpClientBackend.SoulLink
            ?NativeStartupMessage(row.Account)
            :leavingNative?"已停止此账号的 SoulLink RDP 后台自动连接。返回 SoulLink RDP 后，请到设置重新勾选。"
            :row.Console?.IsConnected==true?"下次打开画面使用已选客户端，原连接不变。":"已保存客户端设置";
    }

    private void FreeRdpInitialMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingConfig || _editing is not { } row || !CanEditRdpAutoMode(row.Account)) return;
        var mode = (RdpRenderMode)TagOf(FreeRdpRenderModeCombo, (int)row.Account.RdpInitialRenderMode);
        if (mode is not (RdpRenderMode.Normal or RdpRenderMode.Reduced or RdpRenderMode.Off or RdpRenderMode.Auto) ||
            mode == row.Account.RdpInitialRenderMode) return;

        row.Account.RdpInitialRenderMode = mode;
        ConfigStore.Save(App.Config);
        if (row.Account.RdpBackend == RdpClientBackend.SoulLink)
        {
            CfgSub.Text = "已自动保存，下次连接画面时生效";
            return;
        }
        bool applied = row.Console is { UsesFreeRdp: true } console && console.SetFreeRdpMode(mode);
        CfgSub.Text = !applied ? "已自动保存，连接画面后生效"
            : row.Console!.FreeRdpWaitingToApplyStartupMode ? "已自动保存，启动阶段结束后切换模式"
            : "已自动保存，已发送画面模式切换";
    }

    private void FreeRdpDecodePreference_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingConfig || _editing is not { } row || !RdpConsole.FreeRdpAvailableFor(row.Account)
            || row.Account.RdpBackend != RdpClientBackend.FreeRdp
            || sender is not RadioButton { IsChecked: true, IsEnabled: true, Tag: RdpH264DecodePreference preference }
            || row.Account.SavedRdpH264DecodePreference == preference) return;

        row.Account.SetRdpH264DecodePreference(preference);
        ConfigStore.Save(App.Config);
        UpdateFreeRdpDecodeOptions(row.Account, ExperimentalModule.RenderFeature);
        CfgSub.Text = row.Console is { IsConnected: true } or { IsRdpConnecting: true }
            ? "已自动保存，重连画面后应用解码方式" : "已自动保存，连接画面时应用解码方式";
    }

    private void FreeRdpPresenter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingConfig || _editing is not { } row || row.Account.RdpBackend != RdpClientBackend.FreeRdp
            || !RdpConsole.FreeRdpAvailableFor(row.Account) || ExperimentalModule.RenderFeature?.HasNativePresenter != true
            || FreeRdpPresenterCombo.SelectedIndex < 0) return;
        bool native = FreeRdpPresenterCombo.SelectedIndex == 1;
        if (row.Account.RdpUseNativeDxgi == native) return;
        row.Account.RdpUseNativeDxgi = native;
        RdpConsole.ResetFreeRdpPresenter(row.Account);
        ConfigStore.Save(App.Config);
        CfgSub.Text = row.Console is { IsConnected: true } or { IsRdpConnecting: true }
            ? "已保存，重连该账号的画面后切换呈现后端" : "已保存，下次连接时生效";
    }

    private void FreeRdpCodec_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingConfig || _editing is not { } row || row.Account.RdpBackend != RdpClientBackend.FreeRdp
            || !RdpConsole.FreeRdpAvailableFor(row.Account) || ExperimentalModule.RenderFeature?.HasCodecPreferences != true
            || FreeRdpCodecCombo.SelectedValue is not RdpGraphicsCodecMode mode || row.Account.RdpGraphicsCodecMode == mode)
            return;

        row.Account.RdpGraphicsCodecMode = mode;
        UpdateFreeRdpDecodeOptions(row.Account, ExperimentalModule.RenderFeature);
        ConfigStore.Save(App.Config);
        CfgSub.Text = row.Console is { IsConnected: true } or { IsRdpConnecting: true }
            ? "已自动保存，重连画面后应用编码偏好" : "已自动保存，连接画面时应用编码偏好";
    }

    private void UpdateFreeRdpDecodeOptions(Account account, IExperimentalRdpRender? feature)
    {
        bool compatibleOnly = feature?.HasCodecPreferences == true &&
            account.EffectiveRdpGraphicsCodecMode == RdpGraphicsCodecMode.NonAvc;
        FreeRdpDecodeOptions.Visibility = feature != null ? Visibility.Visible : Visibility.Collapsed;
        FreeRdpDecodeChoices.IsEnabled = !compatibleOnly;
        var probe = ReferenceEquals(feature, _freeRdpAdapterProbeFeature) ? _freeRdpAdapterProbe : null;
        var adapters = probe?.IsCompletedSuccessfully == true ? probe.Result : null;
        bool hasIntegrated = (adapters.GetValueOrDefault() & RdpHardwareDecodeAdapters.Integrated) != 0;
        bool hasDiscrete = (adapters.GetValueOrDefault() & RdpHardwareDecodeAdapters.Discrete) != 0;
        FreeRdpDecodeIntegrated.IsEnabled = hasIntegrated;
        FreeRdpDecodeDiscrete.IsEnabled = hasDiscrete;
        string? reason = compatibleOnly ? "所选兼容图形模式不使用 H.264。"
            : feature?.HasHardwareDecodeClient != true ? "当前 FreeRDP 模块没有硬解运行时。"
            : !feature.HasHardwareAdapterPreferences ? "当前 FreeRDP 模块不支持选择显卡。"
            : probe is { IsCompleted: false } ? "正在检测显卡的 H.264 硬解能力。"
            : adapters == null ? "暂时无法确认显卡的 H.264 硬解能力。" : null;
        FreeRdpDecodeIntegrated.ToolTip = reason ?? (hasIntegrated ? null : "未检测到支持 H.264 硬解的核显。");
        FreeRdpDecodeDiscrete.ToolTip = reason ?? (hasDiscrete ? null : "未检测到支持 H.264 硬解的独显。");
        string? devices = reason ?? ((hasIntegrated, hasDiscrete) switch
        {
            (false, false) => "未检测到支持 H.264 硬解的核显或独显。",
            (false, true) => "未检测到支持 H.264 硬解的核显。",
            (true, false) => "未检测到支持 H.264 硬解的独显。",
            _ => null
        });
        string timing = compatibleOnly ? "已保留解码偏好。"
            : account.EffectiveRdpH264DecodePreference == RdpH264DecodePreference.HardwareAutomatic
                ? "此账号仍沿用原来的自动硬解设置。选定一种方式后，下次连接时生效。"
                : feature is { HasHardwareDecodeClient: true, HasHardwareAdapterPreferences: true }
                  && account.SavedRdpH264DecodePreference == null
                  && account.EffectiveRdpGraphicsCodecMode == RdpGraphicsCodecMode.Automatic
                    ? "当前沿用默认软解。选择「软解」后重连，自动协商可使用 AVC 软件解码。"
                : "仅应用到此账号。重连后生效。";
        FreeRdpDecodeHint.Text = devices == null ? timing : devices + timing;
    }

    private void RefreshFreeRdpAdaptersOnActivation()
    {
        if (_editing?.Account is not { RdpBackend: RdpClientBackend.FreeRdp } account)
        {
            StartFreeRdpAdapterProbe(null);
            return;
        }
        var feature = ExperimentalModule.RenderFeature;
        StartFreeRdpAdapterProbe(feature, refresh: true);
        UpdateFreeRdpDecodeOptions(account, feature);
    }

    private void StartFreeRdpAdapterProbe(IExperimentalRdpRender? feature, bool refresh = false)
    {
        if (feature is not { HasHardwareDecodeClient: true, HasHardwareAdapterPreferences: true })
        {
            _freeRdpAdapterProbeFeature = null;
            _freeRdpAdapterProbe = null;
            return;
        }

        if (ReferenceEquals(feature, _freeRdpAdapterProbeFeature) && _freeRdpAdapterProbe is { } existing
            && (!refresh || !existing.IsCompleted))
            return;
        _freeRdpAdapterProbeFeature = feature;
        var probe = ReadFreeRdpAdaptersAsync(feature);
        _freeRdpAdapterProbe = probe;
        _ = CompleteFreeRdpAdapterProbeAsync(feature, probe);
    }

    private static async Task<RdpHardwareDecodeAdapters?> ReadFreeRdpAdaptersAsync(IExperimentalRdpRender feature)
    {
        try { return await feature.GetHardwareDecodeAdaptersAsync(CancellationToken.None); }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException
            or System.IO.IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private async Task CompleteFreeRdpAdapterProbeAsync(IExperimentalRdpRender feature, Task<RdpHardwareDecodeAdapters?> probe)
    {
        await probe;
        if (ReferenceEquals(probe, _freeRdpAdapterProbe) && ReferenceEquals(feature, ExperimentalModule.RenderFeature)
            && _editing?.Account is { RdpBackend: RdpClientBackend.FreeRdp } account)
            UpdateFreeRdpDecodeOptions(account, feature);
    }

    private static bool CanEditRdpAutoMode(Account? account) =>
        account?.RdpBackend == RdpClientBackend.SoulLink ||
        account?.RdpBackend == RdpClientBackend.FreeRdp && RdpConsole.FreeRdpAvailableFor(account);

    private void FreeRdpTuning_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loadingConfig || _editing is not { } row || sender is not TextBox box || !CanEditRdpAutoMode(row.Account)) return;
        bool frameRate = ReferenceEquals(box, FreeRdpReducedFpsBox);
        bool freeRdp = row.Account.RdpBackend == RdpClientBackend.FreeRdp;
        if (frameRate && !freeRdp) return;
        bool inputIdle = ReferenceEquals(box, FreeRdpInputIdleBox);
        int lower = frameRate || inputIdle ? 1 : 0;
        int upper = inputIdle ? Account.MaximumRdpInputIdleSeconds
            : frameRate ? Account.MaximumRdpReducedFrameRate : Account.MaximumRdpBgiIdleSeconds;
        if (!int.TryParse(box.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            || value < lower || value > upper)
        {
            CfgSub.Text = $"请输入 {lower} 至 {upper} 的整数";
            return;
        }

        if (inputIdle)
        {
            if (row.Account.RdpInputIdleSeconds == value) return;
            row.Account.RdpInputIdleSeconds = value;
        }
        else if (frameRate)
        {
            if (row.Account.RdpReducedFrameRate == value) return;
            row.Account.RdpReducedFrameRate = value;
        }
        else
        {
            if (row.Account.RdpBgiIdleSeconds == value) return;
            row.Account.RdpBgiIdleSeconds = value;
        }

        ConfigStore.Save(App.Config);
        if (freeRdp)
        {
            if (inputIdle) row.Console?.SetFreeRdpInputIdleSeconds(value);
            else row.Console?.SetFreeRdpTuning(row.Account.RdpReducedFrameRate, row.Account.RdpBgiIdleSeconds);
        }
        else if (_nativeTabs.TryGetValue(row.Account.Id, out var tab) && OwnsNativeTab(tab))
            tab.Live?.RefreshConnectionInfo();
        CfgSub.Text = "已自动保存";
    }

    private void FreeRdpTuning_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_loadingConfig || _editing?.Account is not { } account || sender is not TextBox box) return;
        bool frameRate = ReferenceEquals(box, FreeRdpReducedFpsBox);
        int value = ReferenceEquals(box, FreeRdpInputIdleBox) ? account.RdpInputIdleSeconds
            : frameRate ? account.RdpReducedFrameRate : account.RdpBgiIdleSeconds;
        string saved = value
            .ToString(CultureInfo.InvariantCulture);
        if (box.Text == saved) return;
        box.Text = saved;
        CfgSub.Text = "已显示保存的数值";
    }

    private void OnFreeRdpStateChanged(UserRow row, RdpConsole console)
    {
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(() => OnFreeRdpStateChanged(row, console));
            return;
        }

        if (!ReferenceEquals(row.Console, console)) return;
        PublishRdpViewStatus(row);
        if (ReferenceEquals(_viewing?.Console, console)) RefreshFreeRdpViewOps();
    }

    private static void PublishRdpViewStatus(UserRow row)
    {
        var console = row.Console;
        var state = console switch
        {
            { IsConnected: true, FreeRdpDisplayStalled: true } => "local-frozen",
            { IsConnected: true, UsesFreeRdp: true } => FreeRdpViewState(console.FreeRdpEffectiveState),
            { IsConnected: true } => "normal",
            { IsRdpConnecting: true } => "connecting",
            _ => "disconnected"
        };
        RdpViewStatus.Set(row.Account.Id, new(state, console?.FreeRdpPresentedFramesPerSecond,
            state == "reduced" ? row.Account.RdpReducedFrameRate : null));
    }

    private static string FreeRdpViewState(int state) => state switch
    {
        1 => "normal",
        2 => "paused",
        3 or 5 => "render-paused",
        4 => "reduced",
        6 => "waiting-mask",
        7 => "restoring",
        9 => "restore-timeout",
        _ => "connecting"
    };

    private void RefreshFreeRdpViewOps()
    {
        var console = _viewing?.Console;
        bool show = FreeRdpConnectionStatus.Visibility != Visibility.Visible
            && console is { UsesFreeRdp: true } && RdpConsole.FreeRdpAvailableFor(_viewing?.Account);
        FreeRdpViewOps.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        bool showCodec = show && console?.FreeRdpHasCodecPreferences == true;
        FreeRdpCodecDetails.Visibility = showCodec ? Visibility.Visible : Visibility.Collapsed;
        ReconnectCaption.Visibility = Visibility.Visible;
        if (!show || console == null) return;
        if (showCodec)
            FreeRdpCodecDetails.SetCodecs(console.FreeRdpReceivedGraphicsCodecs,
                console.FreeRdpHasPresentedFrame ? "图形编码待确认" : "等待图形帧");

        int state = console.FreeRdpEffectiveState;
        var mode = _viewing!.Account.RdpInitialRenderMode;
        if (mode == RdpRenderMode.Pause) mode = RdpRenderMode.Normal;
        (string label, string detail) = FreeRdpViewState(state) switch
        {
            "normal" => ("正常", "保持 RDP 图形传输，本地按正常模式提交画面"),
            "paused" => ("RDP 已暂停", "远端 RDP 图形传输已暂停，会话仍连接"),
            "render-paused" => ("前端渲染已暂停", "图形传输继续，本地不刷新 RDP 画面"),
            "reduced" => ($"已降帧·{_viewing?.Account.RdpReducedFrameRate ?? Account.DefaultRdpReducedFrameRate}帧", "图形传输继续，本地按设置的帧率刷新画面"),
            "waiting-mask" => ("等待远端遮罩", "正在等待远端桌面显示遮罩"),
            "restoring" => ("等待画面恢复", "正在等待遮罩撤除后的新画面"),
            "restore-timeout" => ("画面恢复超时", "解除暂停后，尚未收到此连接的新画面。"),
            _ => ("连接中", "FreeRDP 正在连接或等待画面状态")
        };
        if (state is 1 or 4 && !console.FreeRdpHasPresentedFrame)
            (label, detail) = ("等首帧", "RDP 会话已连接，正在等待第一帧画面");
        if (mode == RdpRenderMode.Auto)
        {
            string activity = (BgiRuntimeStatus.Activity)console.FreeRdpBgiActivity switch
            {
                BgiRuntimeStatus.Activity.Idle => "空闲",
                BgiRuntimeStatus.Activity.Active => "运行中",
                BgiRuntimeStatus.Activity.Starting => "启动中",
                _ => "状态未知"
            };
            detail += " · 自动模式 · BGI " + activity;
        }
        if (console.FreeRdpWaitingToApplyStartupMode)
            detail += " · 收到画面 10 秒后应用所选模式";
        if (console.FreeRdpLiveOverride)
            detail += " · 直播中 · 保持 RDP 图形传输";
        if (console.FreeRdpKeepsPicture)
            detail += " · 交互期间保持画面";

        if (console.FreeRdpPresenterStatus is { } presenter) detail += " · " + presenter;
        if (console.FreeRdpRequestsHardwareDecode)
        {
            bool confirmed = console.FreeRdpHasHardwareDecode;
            if (confirmed && state == 1 && console.FreeRdpHasPresentedFrame)
                label = "正常 · 硬解";
            detail += confirmed ? " · 本次连接已确认使用 H.264 D3D11VA 硬解"
                : " · 已请求 H.264 硬解，当前尚无 D3D11VA 解码回执";
            if (!confirmed && !string.IsNullOrWhiteSpace(console.FreeRdpReceivedGraphicsCodecs))
                detail += " · 本次连接已收到 " + console.FreeRdpReceivedGraphicsCodecs;
        }

        switch (console.FreeRdpRemoteMaskStatus)
        {
            case RdpRemoteMaskSession.Status.Visible:
                if (state == 6) label = "等待遮罩画面到达";
                detail += " · 远端助手已确认遮罩显示";
                break;
            case RdpRemoteMaskSession.Status.Waiting:
                label = "等待远端遮罩";
                detail += " · 远端遮罩尚未确认显示";
                break;
            case RdpRemoteMaskSession.Status.Removing:
                label = "正在撤除远端遮罩";
                detail += " · 等待远端确认遮罩已隐藏";
                break;
            case RdpRemoteMaskSession.Status.Unavailable:
                if (state is not (2 or 3))
                    label = state == 7 ? "撤除遮罩未确认" : "远端遮罩未确认";
                detail += " · 未收到远端遮罩助手的有效确认";
                break;
        }

        if (mode == RdpRenderMode.Auto)
            label = console.FreeRdpWaitingToApplyStartupMode ? "自动 · 启动中" : "自动 · " + label;

        if (console.FreeRdpDisplayStalled)
            (label, detail) = ("画面已停滞", "已收到图形更新，本地画面未刷新。恢复显示后将自动撤销本地遮罩。");

        if (FreeRdpStateText.Text != label)
        {
            FreeRdpStateText.Text = label;
            UIElementAutomationPeer.FromElement(FreeRdpStateText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
        FreeRdpModeButton.ToolTip = detail + "。点击切换画面模式。";
        AutomationProperties.SetName(FreeRdpModeButton, detail + "。切换画面模式");

        FreeRdpModeButton.IsEnabled = state != 0;
        FreeRdpNormalItem.IsChecked = mode == RdpRenderMode.Normal;
        FreeRdpReducedItem.IsChecked = mode == RdpRenderMode.Reduced;
        FreeRdpOffItem.IsChecked = mode == RdpRenderMode.Off;
        FreeRdpAutoItem.IsChecked = mode == RdpRenderMode.Auto;
    }

    private void FreeRdpMode_Click(object sender, RoutedEventArgs e)
    {
        FreeRdpModeMenu.PlacementTarget = FreeRdpModeButton;
        FreeRdpModeMenu.Placement = PlacementMode.Bottom;
        FreeRdpModeMenu.IsOpen = true;
    }

    private void FreeRdpModeItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: RdpRenderMode mode }) SetFreeRdpToolbarMode(mode);
    }

    private void SetFreeRdpToolbarMode(RdpRenderMode mode)
    {
        var row = _viewing;
        if (row?.Console is not { UsesFreeRdp: true } console || !RdpConsole.FreeRdpAvailableFor(row.Account)) return;
        if (!console.SetFreeRdpMode(mode))
            LogBus.Warn("画面模式未切换", "FreeRDP 画面尚未就绪");
        else if (row.Account.RdpInitialRenderMode != mode)
        {
            row.Account.RdpInitialRenderMode = mode;
            ConfigStore.Save(App.Config);
            if (ReferenceEquals(_editing?.Account, row.Account))
                LoadFreeRdpSettings(row.Account);
        }
        RefreshFreeRdpViewOps();
    }
}
