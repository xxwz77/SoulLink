using System;
using System.Runtime.CompilerServices;
using SoulLink.Models;
using SoulLink.Services;
using Forms = System.Windows.Forms;

namespace SoulLink.Controls;

public sealed partial class RdpConsole
{
    private IDisposable? _frameWatch;
    private RdpLocalFrameStall _frameProgress;
    private Forms.Label? _stallMask;
    private static readonly ConditionalWeakTable<Account, object> AvoidDxgi = new();
    internal static void ResetFreeRdpPresenter(Account account) => AvoidDxgi.Remove(account);
    internal bool FreeRdpDisplayStalled => _stallMask != null;

    private void SyncFreeRdpFrameWatch()
    {
        if (!_disposed && _freeRdp != null && IsVisible && _nativeVisibleState != false)
        {
            _frameWatch ??= TickHub.Register("FreeRdp.FrameProgress", 1, ObserveFreeRdpDisplay);
            return;
        }
        _frameWatch?.Dispose();
        _frameWatch = null;
        if (_disposed || _freeRdp == null) ResetFreeRdpDisplay();
        else _frameProgress.Suspend();
    }

    private void ResetFreeRdpDisplay()
    {
        _frameProgress = default;
        if (_stallMask == null) return;
        var mask = _stallMask;
        _stallMask = null;
        mask.Dispose();
        ApplyHostEnabled(!ShieldLocked);
        FreeRdpStateChanged?.Invoke(this);
    }

    private void ObserveFreeRdpDisplay()
    {
        if (_disposed ||
            _freeRdpPanel is not { IsDisposed: false, IsHandleCreated: true } panel ||
            _freeRdp is not { InputWindow: var hwnd, EffectiveState: 1, HasPresentedFrame: true,
                LiveOverride: false, RemoteMaskStatus: RdpRemoteMaskSession.Status.Off } client ||
            hwnd == 0)
        {
            ResetFreeRdpDisplay();
            return;
        }
        if (!IsVisible || !_host.IsVisible || _nativeVisibleState == false ||
            _ownerWindow is not { IsVisible: true, WindowState: not System.Windows.WindowState.Minimized } ||
            GetFreeRdpProperty(hwnd, "SoulLink.Dev.Rdp.ViewportState.v1") is not (2 or 3))
        {
            _frameProgress.Suspend();
            return;
        }

        long received = GetFreeRdpProperty(hwnd, "SoulLink.Dev.Rdp.ReceivedFrames.v1").ToInt64();
        long presented = GetFreeRdpProperty(hwnd, "SoulLink.Dev.Rdp.PresentedFrames.v1").ToInt64();
        _frameProgress.Observe(hwnd, received, presented, Environment.TickCount64);
        if (!_frameProgress.Stalled)
        {
            if (_stallMask != null)
            {
                ApplicationLog.Write("RDP", $"FreeRDP 本地停滞提示撤销 · 已收 {received} · 已提交 {presented}", Account?.UserName);
                ResetFreeRdpDisplay();
            }
            return;
        }
        if (_stallMask != null) return;

        // A blocked native Present also blocks the single pending upload.
        // Repainting cannot retire that job. Keep session restart user-controlled.
        bool fallback = Account is { RdpUseNativeDxgi: true } &&
            GetFreeRdpProperty(hwnd, "SoulLink.Dev.Rdp.Presenter.v1") == 2;
        if (fallback) AvoidDxgi.GetOrCreateValue(Account!);

        // A sibling HWND respects the viewport clip even in scrolled tiles.
        // Never paint the failure notice into the Windows session used by BGI.
        _stallMask = new Forms.Label
        {
            AutoSize = false, Dock = Forms.DockStyle.Fill, TabStop = false,
            TextAlign = System.Drawing.ContentAlignment.MiddleCenter,
            BackColor = System.Drawing.Color.FromArgb(17, 27, 42),
            ForeColor = System.Drawing.Color.White,
            Text = fallback
                ? "画面已停滞\r\n\r\n本地显示未响应。重连此账号将使用 SDL 兼容显示。"
                : "画面已停滞\r\n\r\n正在等待本地显示恢复。若长时间未恢复，请使用工具栏重连。"
        };
        panel.Controls.Add(_stallMask);
        _stallMask.BringToFront();
        if (_captured) ReleaseCapture("本地画面停滞");
        ApplyHostEnabled(false);
        client.NotifyViewportShown();
        ApplicationLog.Write("RDP", $"FreeRDP 收帧持续但本地提交停滞，已显示本地遮罩并请求重绘 · 已收 {received} · 已提交 {presented}", Account?.UserName);
        FreeRdpStateChanged?.Invoke(this);
    }
}
