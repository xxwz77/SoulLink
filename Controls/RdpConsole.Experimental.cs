using System;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Controls;

public sealed partial class RdpConsole
{
    private bool _experimentalRdpAvailable;
    private string? _pointerProtectionProperty;

    private void AttachExperimentalRdp()
    {
        _experimentalRdpAvailable = ExperimentalModule.Enabled;
        DesktopPlugins.Changed += OnExperimentalRdpChanged;
        RemoteLink.Changed += OnExperimentalRdpChanged;
        App.SettingsChanged += OnExperimentalRdpChanged;
    }

    private void DetachExperimentalRdp()
    {
        DesktopPlugins.Changed -= OnExperimentalRdpChanged;
        RemoteLink.Changed -= OnExperimentalRdpChanged;
        App.SettingsChanged -= OnExperimentalRdpChanged;
    }

    private void OnExperimentalRdpChanged()
    {
        bool observedFileDropEnabled = FileDropEnabled;
        if (Dispatcher.CheckAccess()) Refresh();
        else if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.InvokeAsync(Refresh);

        void Refresh()
        {
            if (_disposed) return;
            // Invalidate existing drops even if the module restarted before this
            // dispatcher callback was reached.
            if (!observedFileDropEnabled) UpdateFileDropRegistration(forceDisabled: true);
            if (FileDropEnabled) UpdateFileDropRegistration();
            bool available = ExperimentalModule.Enabled;
            if (_experimentalRdpAvailable == available) return;
            _experimentalRdpAvailable = available;
            if (IsConnected && (_pointerProtectionProperty != null) != WantsLocalPointerProtection(App.Config.Settings))
                LogBus.Info("RDP 光标保护需重连后应用", Account?.Caption ?? "");
        }
    }

    private static bool WantsLocalPointerProtection(AppSettings settings)
        => ExperimentalModule.Enabled && settings.RdpProtectLocalPointer;

    // ActiveX accepts these properties only before connecting. The property name
    // is sufficient to clear the setting after the enabling module unloads.
    private string? ConfigureLocalPointerProtection(bool enabled)
    {
        string? property = _pointerProtectionProperty;
        if (!enabled && property == null) return null;
        try
        {
            var control = (IMsRdpExtendedSettings)(object)_ocx!;
            if (enabled)
            {
                if (DesktopPlugins.GetActive(ExperimentalModule.Id) is not IExperimentalRdpFeatures capability)
                    throw new InvalidOperationException("实验功能模块未提供 RDP 光标保护。");
                capability.EnableLocalPointerProtection(control, ref _pointerProtectionProperty);
            }
            else
            {
                object off = false;
                control.SetProperty(property!, ref off);
                if (control.GetProperty(property!) is not false)
                    throw new InvalidOperationException("RDP 控件未确认已关闭光标保护。");
                _pointerProtectionProperty = null;
            }
            return null;
        }
        catch (Exception ex)
        {
            Debug("RDP 光标保护设置失败：" + ex.Message);
            SetStatus("RDP 控件未确认主会话光标保护设置");
            return enabled
                ? "本机 RDP 控件未确认光标保护，已取消连接。可在 RDP 通用设置关闭「保护主会话光标」后重试。"
                : "本机 RDP 控件未确认已关闭光标保护。请关闭当前 RDP 画面，再重新打开。";
        }
    }
}
