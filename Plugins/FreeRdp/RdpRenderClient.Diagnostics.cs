using System;
using System.Collections.Generic;
using SoulLink.Services;

namespace SoulLink.Plugins.FreeRdp;

internal sealed partial class RdpRenderClient
{
    private const string RemovalDiagnosticsProperty = "SoulLink.Dev.Rdp.RemovalDiagnostics.v1";
    private const string RemovalFrameBaselineProperty = "SoulLink.Dev.Rdp.RemovalFrameBaseline.v1";
    private const int RemovingMaskState = 7;
    private const int MaskRecoveryTimedOutState = 9;
    private RdpNativeDiagnostics? _nativeDiagnostics;
    private string? _notifiedGraphicsCodecs;
    private readonly HashSet<int> _loggedRemovalStages = new();
    private RenderMetrics _maskRemovalBaseline;
    private long _maskRemovalStartedAt;
    private long _nextRemovalReportAt;
    private bool _maskRecoveryTimeoutLogged;
    private long _lastViewportClickLoggedAt;
    private bool _reportRateAfterClick;

    [Flags]
    private enum RemovalStage
    {
        Observed = 1,
        Confirmed = 2,
        TransportPaused = 4,
        ViewportHidden = 8,
        NoDesktop = 16,
        MarkerStillPresent = 32,
        PresentRetry = 64,
        NoNewUpdate = 128,
        DrawHeld = 256,
        WaitingForCommit = 512,
    }

    private void RecordClientExit(int code)
    {
        var diagnosis = _nativeDiagnostics?.DescribeExit(code) ?? $"退出码 {code}";
        string message = $"FreeRDP 客户端已退出 · {diagnosis} · 退出前画面状态 {EffectiveState} · 模式 {CurrentMode} · 遮罩 {RemoteMaskStatus}";
        if (code == 0 || _closing) ApplicationLog.Write("RDP", message, _sessionName);
        else ApplicationLog.WriteCritical("RDP", message, _sessionName);
    }

    private void RecordViewportClick(long forwardedAt)
    {
        long now = Environment.TickCount64;
        if (_lastViewportClickLoggedAt != 0 && now - _lastViewportClickLoggedAt < 5000) return;
        _lastViewportClickLoggedAt = now;
        _reportRateAfterClick = true;
        var metrics = ReadRenderMetrics();
        string decode = HardwareDecodeConfirmed ? "D3D11VA 已确认" : HardwareDecodeRequested ? "硬解待确认" : "未启用硬解";
        ApplicationLog.Write("RDP", $"FreeRDP 视口请求接管 · 模式 {CurrentMode} · 状态 {EffectiveState} · 配置降帧 {_reducedFrameRate} fps · " +
            $"解码 {decode} · 已收 {metrics.ReceivedFrames} · 已提交 {metrics.PresentedFrames} · 视口转发 tick {forwardedAt}", _sessionName);
    }

    private void RecordMaskRemovalDelay(int state, RdpRemoteMaskSession.Status mask)
    {
        if (!IsMaskRecoveryState(state))
        {
            if (_maskRemovalStartedAt == 0) return;
            _maskRemovalStartedAt = 0;
            _maskRecoveryTimeoutLogged = false;
            _loggedRemovalStages.Clear();
            return;
        }

        long now = Environment.TickCount64;
        if (_maskRemovalStartedAt == 0)
        {
            _maskRemovalStartedAt = now;
            _nextRemovalReportAt = now + 8000;
            _maskRemovalBaseline = ReadRenderMetrics();
        }
        bool newlyTimedOut = state == MaskRecoveryTimedOutState && !_maskRecoveryTimeoutLogged;
        _maskRecoveryTimeoutLogged = state == MaskRecoveryTimedOutState;
        if (!newlyTimedOut && now - _maskRemovalStartedAt < 8000) return;

        var stage = (RemovalStage)ReadProperty(RemovalDiagnosticsProperty);
        // Report each reason once during the wait, plus a snapshot each minute.
        if (!_loggedRemovalStages.Add((int)stage) && now < _nextRemovalReportAt && !newlyTimedOut) return;
        _nextRemovalReportAt = now + 60000;
        var metrics = ReadRenderMetrics();
        long baseline = ReadCounter(RemovalFrameBaselineProperty);
        string receivedAfterConfirmation = (stage & RemovalStage.Confirmed) != 0 && baseline > 0
            ? $" · 撤除确认后新图形 {Math.Max(0, metrics.ReceivedFrames - (baseline - 1))}"
            : "";
        string reason = DescribeRemovalStage(stage);
        ApplicationLog.Write("RDP",
            $"FreeRDP 状态 {state} · 等待 {now - _maskRemovalStartedAt} ms · 远端遮罩 {mask} · 视口状态 {_lastViewportState} · {reason} · " +
            $"恢复期间新图形 {Math.Max(0, metrics.ReceivedFrames - _maskRemovalBaseline.ReceivedFrames)} · " +
            $"本地提交 {Math.Max(0, metrics.PresentedFrames - _maskRemovalBaseline.PresentedFrames)}{receivedAfterConfirmation}",
            _sessionName);
    }

    private static bool IsMaskRecoveryState(int state) => state is RemovingMaskState or MaskRecoveryTimedOutState;

    private static string DescribeRemovalStage(RemovalStage stage)
    {
        if ((stage & RemovalStage.Observed) == 0) return "原生恢复阶段暂未报告";
        var reasons = new List<string>
        {
            (stage & RemovalStage.Confirmed) != 0 ? "客户端已收到遮罩撤除确认" : "客户端未收到遮罩撤除确认"
        };
        if ((stage & RemovalStage.TransportPaused) != 0) reasons.Add("RDP 图形传输仍处于暂停");
        if ((stage & RemovalStage.ViewportHidden) != 0) reasons.Add("视口不可绘制，后台仅准备画面");
        if ((stage & RemovalStage.NoDesktop) != 0) reasons.Add("桌面帧缓冲未就绪");
        if ((stage & RemovalStage.MarkerStillPresent) != 0) reasons.Add("已上传的新画面含远端遮罩标记");
        if ((stage & RemovalStage.PresentRetry) != 0) reasons.Add("上传或呈现未完成，等待重试");
        if ((stage & RemovalStage.NoNewUpdate) != 0) reasons.Add("尚未收到更新的图形");
        if ((stage & RemovalStage.DrawHeld) != 0) reasons.Add("当前模式仍在等待暂停遮罩");
        if ((stage & RemovalStage.WaitingForCommit) != 0) reasons.Add("已收到新图形，尚无新纹理提交");
        return string.Join(" · ", reasons);
    }
}
