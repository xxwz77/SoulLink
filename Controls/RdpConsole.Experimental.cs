using System;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Controls;

public sealed partial class RdpConsole
{
    private string? _pointerProtectionProperty;

    private void AttachExperimentalRdp()
    {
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
        }
    }

    private static bool WantsLocalPointerProtection(AppSettings settings)
        => settings.RdpProtectLocalPointer;

    // ActiveX accepts the property only before connecting. Record it immediately
    // after SetProperty succeeds so it can be cleared even if readback fails.
    private string? ConfigureLocalPointerProtection(bool enabled)
    {
        string? property = _pointerProtectionProperty;
        if (!enabled && property == null) return null;
        try
        {
            var control = (IMsRdpExtendedSettings)(object)_ocx!;
            if (enabled)
            {
                const string name = "IgnoreServerGeneratedMouseMoves";
                object requested = true;
                control.SetProperty(name, ref requested);
                _pointerProtectionProperty = name;
                if (control.GetProperty(name) is not bool applied)
                    throw new InvalidOperationException("RDP 控件未返回光标保护状态。");
                if (!applied)
                {
                    _pointerProtectionProperty = null;
                    throw new InvalidOperationException("RDP 控件读回的设置与请求不一致。");
                }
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
